using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Server.Infrastructure.Security;
using FakeRunner = Antiphon.Tests.Application.SessionReconciliationServiceTests.FakeRunnerClient;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Infrastructure.Resilience;
using Antiphon.Tests.Agents;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Npgsql;
using Shouldly;
using TUnit.Core;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0056 slices 1-2: what a launch does when it fails, and what it must NOT treat as a failure.
///
/// Slice 1 — a failed launch has to kill what it started. <c>DisposeAsync</c> is not teardown: on
/// the production <c>RunnerClaudeAdapter</c> it is literally <c>=&gt; ValueTask.CompletedTask</c>,
/// because the agent lives in a detached pty-host that outlives the server. Every catch that only
/// disposed therefore left a live agent behind a row that read Failed — two such sessions were
/// found running on 2026-08-16, one of them three days old.
///
/// Slice 2 — <c>/remote-control</c> is monitoring, not the session's purpose, so its delivery
/// failure must degrade (incident) rather than fail a healthy session. That is the whole incident:
/// a 15-character slash command never reached the composer of a live orchestrator, the launch was
/// declared failed, and everything after it was a correct response to a false signal.
///
/// Every assertion is scoped to the rows this test made (CLAUDE.md: the integration suite shares
/// one Postgres, so an unscoped count also asserts "no other test has data right now").
/// </summary>
[Category("Integration")]
[NotInParallel("AgentSessionLaunchFailure")]
[Category("Slow")]
public class AgentSessionLaunchFailureTests
{
    [Test]
    [Arguments("timeout")]
    [Arguments("cancellation")]
    [Arguments("transport")]
    public async Task Card_input_uncertainty_preserves_session_and_original_attempt(string fault)
    {
        var adapter = new FakeAgentProtocolAdapter { PromptFailure = _ => fault switch
        {
            "timeout" => new PhoneHomeTransportException(PhoneHomeProblemTypes.RequestTimeout, "Input reply timed out"),
            "cancellation" => new OperationCanceledException("Input reply canceled"),
            _ => new HttpRequestException("Input transport lost"),
        }};
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var cardId = await fixture.CreateCardAsync();
        Exception? error = null;
        try { await fixture.StartCardSessionAsync(cardId, "uncertain original work body"); }
        catch (Exception ex) { error = ex; }
        adapter.Killed.ShouldBeFalse($"an ambiguous {fault} does not establish a failed launch: {error}");
        error.ShouldBeNull();
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.CardId == cardId);
        session.Status.ShouldBe(SessionStatus.Running);
        session.EndedAt.ShouldBeNull();
        session.TerminationSource.ShouldBe(SessionTerminationSource.Unknown);
        var attempt = await db.RunAttempts.SingleAsync(a => a.CardId == cardId);
        attempt.Phase.ShouldBe(RunPhase.AwaitingInput);
        var row = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == session.Id);
        row.Body.ShouldBe(attempt.Prompt);
        row.DeferredFromRunAttemptId.ShouldBe(attempt.Id);
        row.Status.ShouldBe(QueuedMessageStatus.Sent);
        row.DeliveryVerdict.ShouldBeNull();
        row.DeliveryAttempts.ShouldBe(1);
        row.LastDeliveryStartedAt.ShouldNotBeNull();
        row.LastDeliveryGeneration.ShouldBe(SessionGeneration.Normalize(session.StartedAt));
        adapter.Prompts.ShouldHaveSingleItem();
    }

    [Test]
    [Arguments(AgentKind.Grok)]
    [Arguments(AgentKind.ClaudeCode)]
    public async Task Sign_in_failure_records_incident_without_waiting_on_its_own_agent_lock(AgentKind kind)
    {
        var home = Path.Combine(Path.GetTempPath(), $"signin-lock-{Guid.NewGuid():N}");
        const string reason = "Provider sign-in required; run login";
        var adapter = new FakeAgentProtocolAdapter
        {
            ReadyResult = false,
            LaunchBlock = new(AgentLaunchBlockKind.ProviderSignInRequired, reason, home),
        };
        var lockWitness = new SignInAgentLockWitness();
        // Bound the old code's cross-connection FK wait. Its incident writer times out,
        // leaving no incident even though the caller owns the blocking agent lock.
        await using var fixture = await LaunchFixture.CreateAsync(adapter,
            configureDb: options => options.AddInterceptors(lockWitness)
                .UseNpgsql(npgsql => npgsql.CommandTimeout(2)));
        await using var db = LaunchFixture.CreateContext();
        await db.AgentSessions.Where(s => s.Id == fixture.SessionId)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.AgentKind, kind));

        await Should.ThrowAsync<AgentLaunchBlockedException>(fixture.LaunchInteractiveAsync());

        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.LaunchBlock.ShouldBe(SessionLaunchBlock.ProviderSignInRequired);
        session.FailureReason.ShouldBe(reason);
        (await db.Agents.SingleAsync(a => a.Id == fixture.AgentId)).Status.ShouldBe(AgentStatus.Failed);
        adapter.Prompts.ShouldBeEmpty();
        adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
        lockWitness.Observed.ShouldBeTrue("failure handling must still exclude agent writers and deletion");
        var incident = await db.AgentIncidents.SingleOrDefaultAsync(i =>
            i.AgentId == fixture.AgentId && i.SessionId == fixture.SessionId
            && i.Kind == AgentIncidentKind.ProviderSignInRequired);
        incident.ShouldNotBeNull("the sign-in incident must persist before failure handling returns");
        incident.FailureReason.ShouldBe(GrokSignInIncident.EpisodeKey(home));
        (await db.Alerts.CountAsync(a => a.AgentId == fixture.AgentId
            && a.SessionId == fixture.SessionId && a.Severity == AlertSeverity.Critical)).ShouldBe(1);
    }

    private sealed class SignInAgentLockWitness : DbCommandInterceptor
    {
        public bool Observed { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            if (!command.CommandText.Contains("SELECT * FROM \"Agents\"", StringComparison.Ordinal)
                || !command.CommandText.Contains("FOR ", StringComparison.Ordinal))
                return result;

            var owner = (NpgsqlConnection)command.Connection!;
            await using var competing = owner.CloneWith(owner.ConnectionString);
            await competing.OpenAsync(cancellationToken);
            await using (var timeout = new NpgsqlCommand("SET lock_timeout = '100ms'", competing))
                await timeout.ExecuteNonQueryAsync(cancellationToken);
            foreach (var sql in new[]
            {
                "UPDATE \"Agents\" SET \"UpdatedAt\" = \"UpdatedAt\" WHERE \"Id\" = @id",
                "DELETE FROM \"Agents\" WHERE \"Id\" = @id",
            })
            {
                await using var writer = new NpgsqlCommand(sql, competing);
                writer.Parameters.AddWithValue("id", command.Parameters[0].Value!);
                var blocked = await Should.ThrowAsync<PostgresException>(
                    () => writer.ExecuteNonQueryAsync(cancellationToken));
                blocked.SqlState.ShouldBe(PostgresErrorCodes.LockNotAvailable);
            }
            Observed = true;
            return result;
        }
    }

    [Test]
    public Task Interactive_effort_dialog_block_persists_reason_and_cleanup() => VerifyEffortBlockAsync(false);

    [Test]
    public Task Card_effort_dialog_block_withholds_boot_and_cleans_up() => VerifyEffortBlockAsync(true);

    private static async Task VerifyEffortBlockAsync(bool cardLaunch)
    {
        const string reason = "requested=xhigh; current=xhigh; suggested=high; selected=Keep; Enter=3; settle deadline exhausted";
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false,
            LaunchBlock = new(AgentLaunchBlockKind.EffortDialogNotCleared, reason) };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        Guid? card = cardLaunch ? await fixture.CreateCardAsync() : null;
        if (card is { } cardId)
            await Should.ThrowAsync<AgentLaunchBlockedException>(fixture.StartCardSessionAsync(cardId, "boot-must-not-be-sent", kind: AgentKind.ClaudeCode));
        else await Should.ThrowAsync<AgentLaunchBlockedException>(fixture.LaunchInteractiveAsync());
        adapter.Lifecycle.ShouldBe(cardLaunch ? ["Kill", "Dispose"] : ["KillGeneration", "Dispose"]);
        adapter.Prompts.ShouldBeEmpty();
        await using var db = LaunchFixture.CreateContext();
        var session = card is { } id ? await db.AgentSessions.SingleAsync(s => s.CardId == id)
            : await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.LaunchBlock.ShouldBe(SessionLaunchBlock.EffortDialogNotCleared);
        session.FailureReason.ShouldBe(reason);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        if (card is { } c) (await db.RunAttempts.SingleAsync(a => a.CardId == c)).Phase.ShouldBe(RunPhase.Failed);
    }

    [Test]
    public async Task Grok_failed_startup_stays_owned_and_recoverable_until_kill_is_confirmed()
    {
        var adapter = new FakeAgentProtocolAdapter { KillResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        adapter.RegisterOnStart = fixture.Runtime;
        await fixture.LaunchInteractiveAsync();
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.AgentKind = AgentKind.Grok;
        session.GrokRulesState = GrokRulesState.Failed;
        session.GrokRulesFailure = "grok_rules_initialization_failed: timeout";
        await db.SaveChangesAsync();
        var service = fixture.Services.GetRequiredService<AgentSessionService>();
        await service.FailRecoveredRulesStartupAsync(session.Id, CancellationToken.None);
        await db.Entry(session).ReloadAsync();
        session.Status.ShouldBe(SessionStatus.Running, "unconfirmed cleanup must stay visible to periodic recovery");
        session.EndedAt.ShouldBeNull();
        adapter.Exited.IsCompleted.ShouldBeFalse();
        adapter.KillCount.ShouldBe(1);
        adapter.KillResult = true;
        await service.FailRecoveredRulesStartupAsync(session.Id, CancellationToken.None);
        await db.Entry(session).ReloadAsync();
        session.Status.ShouldBe(SessionStatus.Failed);
        adapter.KillCount.ShouldBe(2);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Grok_recovered_failed_barrier_reaps_only_uninitialized_startup(bool previouslyReady)
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        adapter.RegisterOnStart = fixture.Runtime;
        await fixture.LaunchInteractiveAsync();
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.AgentKind = AgentKind.Grok;
        session.GrokRulesState = GrokRulesState.Failed;
        session.GrokRulesReadyAt = previouslyReady ? DateTime.UtcNow.AddMinutes(-1) : null;
        session.GrokRulesFailure = "grok_rules_initialization_failed: timeout";
        await db.SaveChangesAsync();
        await fixture.Services.GetRequiredService<AgentSessionService>()
            .FailRecoveredRulesStartupAsync(session.Id, CancellationToken.None);
        await db.Entry(session).ReloadAsync();
        adapter.Killed.ShouldBe(!previouslyReady);
        session.Status.ShouldBe(previouslyReady ? SessionStatus.Running : SessionStatus.Failed);
        if (!previouslyReady)
        {
            session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
            session.FailureReason.ShouldBe("grok_rules_initialization_failed: timeout");
            session.EndedAt.ShouldNotBeNull();
        }
    }

    [Test]
    public async Task A_runner_detect_timeout_409_stamps_DetectTimeout_and_keeps_the_runner_prose()
    {
        await using var fixture = await LaunchFixture.CreateAsync(new FakeAgentProtocolAdapter
            { ThrowOnStart = HerdrSupervisionBackoffTests.Timeout() });
        await Should.ThrowAsync<ConflictException>(fixture.LaunchInteractiveAsync());
        await using var db = LaunchFixture.CreateContext();
        var row = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        row.Status.ShouldBe(SessionStatus.Failed);
        row.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        row.HerdrSupervisionFailureKind.ShouldBe(HerdrSupervisionFailureKind.DetectTimeout);
        row.FailureReason.ShouldContain("did not detect agent kind");
    }

    [Test]
    public async Task A_runner_pane_occupied_409_on_a_row_stamps_NonQualifying()
    {
        await using var fixture = await LaunchFixture.CreateAsync(new FakeAgentProtocolAdapter
            { ThrowOnStart = new ConflictException("occupied", "pane_occupied") });
        await Should.ThrowAsync<ConflictException>(fixture.LaunchInteractiveAsync());
        await using var db = LaunchFixture.CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId)).HerdrSupervisionFailureKind
            .ShouldBe(HerdrSupervisionFailureKind.NonQualifying);
    }

    [Test]
    public async Task Codex_command_line_refusal_409_persists_the_measured_length_and_limit_without_the_instructions()
    {
        const string sentinel = "C0497-LAUNCH-SENTINEL";
        var detail =
            "Session 00000000-0000-0000-0000-000000000001: codex_command_line_too_long: launcher node.exe codex.js measured 30,001 UTF-16 units against an effective budget of 30,000. Shrink the developer instructions or standing prompt; the runner refuses before creating a child.";
        var adapter = new FakeAgentProtocolAdapter
        {
            ThrowOnStart = new ConflictException(detail, CodexLaunchProblemTypes.CommandLineTooLong),
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var ex = await Should.ThrowAsync<ConflictException>(fixture.LaunchInteractiveAsync());
        ex.Code.ShouldBe(CodexLaunchProblemTypes.CommandLineTooLong);
        adapter.Started.ShouldBeFalse();
        adapter.Prompts.ShouldBeEmpty();
        await using var db = LaunchFixture.CreateContext();
        var row = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        row.Status.ShouldBe(SessionStatus.Failed);
        row.FailureReason.ShouldContain("codex_command_line_too_long");
        row.FailureReason.ShouldContain("30,001");
        row.FailureReason.ShouldContain("30,000");
        row.FailureReason.ShouldNotContain(sentinel);
        row.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        row.HerdrSupervisionFailureKind.ShouldBe(HerdrSupervisionFailureKind.NonQualifying);
    }

    // ---- Slice 1: kill before dispose -----------------------------------------------------------

    /// <summary>
    /// The interactive path's catch (the one that leaked cefed08a's replacement). Anything thrown
    /// between StartAsync and the end of the boot sequence must tear the process down, in that
    /// order: kill, then dispose.
    /// </summary>
    [Test]
    public async Task Interactive_launch_failure_kills_the_process_before_disposing_it()
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);

        var launch = fixture.LaunchInteractiveAsync();

        await Should.ThrowAsync<InvalidOperationException>(launch);
        adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
        adapter.KillGenerationCalls.ShouldHaveSingleItem();

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        var agent = await db.Agents.SingleAsync(a => a.Id == fixture.AgentId);
        agent.Status.ShouldBe(AgentStatus.Failed, "the Start API already flipped it to Running");
    }

    [Test]
    public async Task A_verification_binding_whose_generation_disagrees_with_the_launch_field_is_rejected_before_the_process_starts()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var now = DateTime.UtcNow;
        var binding = new VerificationExecutionBinding(
            Guid.NewGuid(),
            new(Guid.NewGuid(), Guid.NewGuid(), new string('a', 40)),
            new(fixture.SessionId, now.AddMinutes(1)),
            new(@"C:\repo", @"C:\repo\.git", @"C:\trees\snapshot", @"C:\repo\.git\worktrees\snapshot",
                "feat/card-task-12345678", Guid.NewGuid()),
            VerificationCustodyBackends.WindowsJob, RunnerStoreId: Guid.NewGuid());
        var spec = new AgentLaunchSpec(
            "fake", AgentKind.ClaudeCode, "fake", [], new Dictionary<string, string>(),
            fixture.Workspace, 120, 30, VerificationBinding: binding);

        var error = await Should.ThrowAsync<ConflictException>(() => fixture.LaunchInteractiveAsync(spec: spec));
        error.Code.ShouldBe(SessionGeneration.BindingMismatch);
        adapter.Started.ShouldBeFalse();

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldContain(SessionGeneration.BindingMismatch);
    }

    [Test]
    public async Task Interactive_sign_in_block_persists_LaunchBlock_and_the_named_reason()
    {
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        var reason = GrokSignInPromptDetector.BlockReason(grokHome);
        var adapter = new FakeAgentProtocolAdapter
        {
            ReadyResult = false,
            LaunchBlock = new AgentLaunchBlock(
                AgentLaunchBlockKind.ProviderSignInRequired, reason, grokHome),
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);

        var launch = fixture.LaunchInteractiveAsync();

        var ex = await Should.ThrowAsync<AgentLaunchBlockedException>(launch);
        ex.Block.Kind.ShouldBe(AgentLaunchBlockKind.ProviderSignInRequired);
        adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.LaunchBlock.ShouldBe(SessionLaunchBlock.ProviderSignInRequired);
        session.FailureReason.ShouldBe(reason);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
    }

    [Test]
    public async Task Interactive_trust_dialog_block_persists_LaunchBlock_and_the_named_reason()
    {
        var cwd = @"C:\logs\antiphon\diagnose";
        var reason = ClaudeBlockingPromptDetector.FormatTrustDialogNotClearedReason(
            cwd,
            ClaudeTrustDialogLayout.HighlightedList,
            "highlight never reached 'Yes, I trust this folder' after j/Down/Ctrl+N; Enter withheld");
        var adapter = new FakeAgentProtocolAdapter
        {
            ReadyResult = false,
            LaunchBlock = new AgentLaunchBlock(
                AgentLaunchBlockKind.TrustDialogNotCleared, reason),
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);

        var launch = fixture.LaunchInteractiveAsync();

        var ex = await Should.ThrowAsync<AgentLaunchBlockedException>(launch);
        ex.Block.Kind.ShouldBe(AgentLaunchBlockKind.TrustDialogNotCleared);
        adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.LaunchBlock.ShouldBe(SessionLaunchBlock.TrustDialogNotCleared);
        session.FailureReason.ShouldBe(reason);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        (await db.AgentIncidents.CountAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.ProviderSignInRequired))
            .ShouldBe(0);
    }

    [Test]
    public async Task Herdr_pairing_refusal_records_SystemRequest()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);

        await using (var db = LaunchFixture.CreateContext())
        {
            var sessionRow = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            sessionRow.SessionBackend = SessionBackend.Herdr;
            var agent = await db.Agents.SingleAsync(a => a.Id == fixture.AgentId);
            agent.Kind = AgentKind.Raw;
            await db.SaveChangesAsync();
        }

        var spec = new AgentLaunchSpec(
            "fake",
            AgentKind.Raw,
            "fake",
            [],
            new Dictionary<string, string>(),
            fixture.Workspace,
            120,
            30,
            Backend: SessionBackend.Herdr);

        var ex = await Should.ThrowAsync<ConflictException>(
            fixture.LaunchInteractiveAsync(spec: spec));
        ex.Code.ShouldBe("herdr_refused");
        adapter.Started.ShouldBeFalse();

        await using var verify = LaunchFixture.CreateContext();
        var session = await verify.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldContain("Raw");
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
    }

    // ---- CARD-0106 S2: the API key tripwire, in the method every launch passes through ----------

    /// <summary>
    /// The tripwire's whole reason to exist, exercised where it lives rather than as a static
    /// helper: a spec that never went through <c>ApiKeyEnvResolver</c> reaches
    /// <c>AgentSessionService.BuildRuntimeLaunchSpec</c>, which is the one method all three
    /// <c>adapter.StartAsync</c> sites go through. It must refuse, and it must refuse BEFORE the
    /// process starts — a child already holding a literal {{key:...}} in its environment would
    /// authenticate as nobody, with no error anywhere to say why.
    /// </summary>
    [Test]
    public async Task An_unresolved_api_key_placeholder_refuses_the_launch_before_the_process_starts()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var unresolved = new AgentLaunchSpec(
            "fake",
            AgentKind.Raw,
            "fake",
            [],
            new Dictionary<string, string> { ["ANTHROPIC_API_KEY"] = "{{key:anthropic-maven}}" },
            fixture.Workspace,
            120,
            30);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            fixture.LaunchInteractiveAsync(spec: unresolved));

        ex.Message.ShouldContain("ANTHROPIC_API_KEY");
        ex.Message.ShouldContain("{{key:anthropic-maven}}");
        adapter.Started.ShouldBeFalse("nothing may launch holding an unresolved placeholder");

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldContain(
            "anthropic-maven", customMessage: "the failure reason names the key to add or fix");
    }

    /// <summary>
    /// The same choke point, for the leak surface the placeholder is banned from: an ARGUMENT. This
    /// is the rule being ENFORCED rather than documented — argv is process-listing-visible and is
    /// quoted into failure reasons, and --append-system-prompt text also lands in the transcript.
    /// </summary>
    [Test]
    public async Task A_placeholder_in_a_launch_argument_refuses_the_launch_too()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var inArgs = new AgentLaunchSpec(
            "fake",
            AgentKind.Raw,
            "fake",
            ["--append-system-prompt", "Authenticate with {{key:anthropic-maven}}."],
            new Dictionary<string, string>(),
            fixture.Workspace,
            120,
            30);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            fixture.LaunchInteractiveAsync(spec: inArgs));

        ex.Message.ShouldContain("environment VALUES only");
        adapter.Started.ShouldBeFalse();
    }

    /// <summary>
    /// The card path's OUTER catch — the finding beyond the original triage. Its two inner timeout
    /// branches already killed; everything else (ready check, remote-control commands, a failing
    /// save) fell through to a dispose-only cleanup and leaked exactly the same way.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ContendedCardLaunchOrDirectResumeDoesNotFail(bool resume)
    {
        var waiter = new WorkspaceAdmissionWaitProbe();
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = true, PromptOutput = "work complete" };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, db => db.AddInterceptors(waiter), services =>
        {
            services.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
            services.AddScoped<WorkspaceUseAdmission>();
            services.AddScoped<IWorkspaceUseAdmissionStore, WorkspaceUseAdmissionStore>();
            services.AddSingleton(Options.Create(new WorkspaceAdmissionSettings { LockTimeoutMilliseconds = 100 }));
        });
        var cardId = await fixture.CreateCardAsync();
        await using var db = LaunchFixture.CreateContext();
        if (resume)
        {
            await db.AgentSessions.Where(s => s.Id == fixture.SessionId).ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.CardId, cardId)
                .SetProperty(s => s.Status, SessionStatus.Stopped));
        }

        await using var holder = new NpgsqlConnection(db.Database.GetConnectionString());
        await holder.OpenAsync();
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        Task operation = resume
            ? fixture.Services.GetRequiredService<AgentSessionService>().ResumeAsync(fixture.SessionId,
                new AgentLaunchSpec("fake", AgentKind.ClaudeCode, "fake", [], new Dictionary<string, string>(),
                    fixture.Workspace, 120, 30), AgentSessionResumeMode.New, CancellationToken.None)
            : fixture.StartCardSessionAsync(cardId, "do the work");
        await waiter.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var stayedPending = await WorkspaceAdmissionWaitProbe.StillWaitingAsync(operation);
        var whileHeld = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.CardId == cardId);
        var launchStartedEarly = adapter.Started;
        await transaction.RollbackAsync();

        stayedPending.ShouldBeTrue(operation.Exception?.GetBaseException().Message);
        whileHeld.Status.ShouldBe(SessionStatus.Starting);
        whileHeld.FailureReason.ShouldBeNull();
        launchStartedEarly.ShouldBeFalse();
        await operation;
        var launched = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.CardId == cardId);
        launched.Status.ShouldBe(SessionStatus.Running);
        launched.StartedAt.ShouldBe(whileHeld.StartedAt);
        launched.FailureReason.ShouldBeNull();
        if (!resume)
            (await db.RunAttempts.AsNoTracking().SingleAsync(a => a.CardId == cardId)).Phase.ShouldBe(RunPhase.Succeeded);
    }

    [Test]
    public Task DirectResumeKeepsItsStartingGenerationDuringReconciliation() =>
        ContendedDirectResumeAsync(replaceGeneration: false);

    [Test]
    public Task DirectResumeRefusesToStartAReplacedGeneration() =>
        ContendedDirectResumeAsync(replaceGeneration: true);

    [Test]
    public Task DirectResumeKeepsItsCardThroughOrchestratorReconciliation() =>
        ContendedDirectResumeAsync(replaceGeneration: false, reconcileCard: true);

    private static async Task ContendedDirectResumeAsync(bool replaceGeneration, bool reconcileCard = false)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var waiter = new WorkspaceAdmissionWaitProbe();
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = true };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, db => db.AddInterceptors(waiter), services =>
        {
            services.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
            services.AddScoped<WorkspaceUseAdmission>();
            services.AddScoped<IWorkspaceUseAdmissionStore, WorkspaceUseAdmissionStore>();
        }, database.ConnectionString, timeProvider: clock);
        var cardId = await fixture.PrepareDirectResumeAsync();
        await using var db = fixture.CreateObserverContext();

        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        var ownership = fixture.Services.GetRequiredService<ILaunchOwnership>();
        var operation = fixture.ResumeDirectAsync(ct);
        AgentSession whileHeld;
        DateTime generation;
        try
        {
            await waiter.WaitForPostgresAsync(holder, transaction, ct);
            var before = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == fixture.SessionId, ct);
            generation = before.StartedAt;
            if (replaceGeneration)
            {
                generation = generation.AddMinutes(1);
                await db.AgentSessions.Where(s => s.Id == fixture.SessionId).ExecuteUpdateAsync(setters => setters
                    .SetProperty(s => s.StartedAt, generation), ct);
            }
            else if (reconcileCard)
            {
                clock.Advance(TimeSpan.FromMinutes(6));
                await using var scope = fixture.Services.CreateAsyncScope();
                var orchestrator = scope.ServiceProvider.GetRequiredService<OrchestratorService>();
                orchestrator.Pause();
                (await orchestrator.PollTickAsync(ct)).Reconciled.ShouldBe(0,
                    "the card orchestrator cannot reconcile the registered Starting generation");
                (await db.Cards.AsNoTracking().SingleAsync(c => c.Id == cardId, ct))
                    .OwnerSessionId.ShouldBe(fixture.SessionId);
                (await db.RetrySchedules.AnyAsync(r => r.CardId == cardId, ct)).ShouldBeFalse();
            }
            else
            {
                // The runner's refreshed inventory is empty even after the Starting grace expires.
                clock.Advance(TimeSpan.FromMinutes(2));
                var reconciler = SessionReconciliationServiceTests.BuildService(db,
                    new SessionReconciliationServiceTests.FakeRunnerClient(),
                    fixture.Services.GetRequiredService<MockEventBus>(), time: clock, ownership: ownership);
                await reconciler.ScanAsync(ct);
            }
            whileHeld = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == fixture.SessionId, ct);
            adapter.Started.ShouldBeFalse();
        }
        finally
        {
            await transaction.RollbackAsync(CancellationToken.None);
            await Task.WhenAny(operation);
        }

        if (replaceGeneration)
        {
            await Should.ThrowAsync<ConflictException>(operation);
            adapter.Started.ShouldBeFalse("the admitted resume lost its generation before it reached the runner");
        }
        else
        {
            whileHeld.Status.ShouldBe(SessionStatus.Starting, "the exact live resume must survive reconciliation past grace");
            await operation;
            adapter.Started.ShouldBeTrue();
        }

        var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == fixture.SessionId, ct);
        session.StartedAt.ShouldBe(generation);
        session.Status.ShouldBe(replaceGeneration ? SessionStatus.Starting : SessionStatus.Running);
        session.FailureReason.ShouldBeNull();
        (await db.Cards.AsNoTracking().SingleAsync(c => c.Id == cardId, ct)).OwnerSessionId.ShouldBe(session.Id);
        ownership.Owns(fixture.SessionId).ShouldBeFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DirectResumeCancellationClearsOnlyItsOwnClaim(bool replaced)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var waiter = new WorkspaceAdmissionWaitProbe();
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter, db => db.AddInterceptors(waiter), services =>
        {
            services.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
            services.AddScoped<WorkspaceUseAdmission>();
            services.AddScoped<IWorkspaceUseAdmissionStore, WorkspaceUseAdmissionStore>();
        }, database.ConnectionString);
        var card = await fixture.PrepareDirectResumeAsync();
        await using var db = fixture.CreateObserverContext();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var holder = new NpgsqlConnection(database.ConnectionString);
        await holder.OpenAsync(ct);
        await using var transaction = await WorkspaceAdmissionWaitProbe.HoldAsync(holder);
        var operation = fixture.ResumeDirectAsync(caller.Token);
        try
        {
            await waiter.WaitForPostgresAsync(holder, transaction, ct);
            var sessions = db.AgentSessions.Where(s => s.Id == fixture.SessionId);
            var claimed = await sessions.AsNoTracking().SingleAsync(ct);
            claimed.Status.ShouldBe(SessionStatus.Starting);
            var generation = claimed.StartedAt;
            var cards = db.Cards.Where(c => c.Id == card);
            (await cards.AsNoTracking().SingleAsync(ct)).OwnerSessionId.ShouldBe(fixture.SessionId);
            if (replaced)
            {
                generation = generation.AddMinutes(1);
                await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, generation), ct);
            }

            caller.Cancel();
            await Should.ThrowAsync<OperationCanceledException>(operation.WaitAsync(ct));
            var observed = await sessions.AsNoTracking().SingleAsync(ct);
            observed.StartedAt.ShouldBe(generation);
            observed.Status.ShouldBe(replaced ? SessionStatus.Starting : SessionStatus.Stopped);
            (await cards.AsNoTracking().SingleAsync(ct)).OwnerSessionId
                .ShouldBe(replaced ? fixture.SessionId : (Guid?)null);
            fixture.Services.GetRequiredService<ILaunchOwnership>().Owns(fixture.SessionId).ShouldBeFalse();
            adapter.Started.ShouldBeFalse();
            adapter.Lifecycle.ShouldBeEmpty();
        }
        finally
        {
            caller.Cancel();
            await transaction.RollbackAsync(CancellationToken.None);
            await Task.WhenAny(operation);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task CancelledPhoneHomeResumeWaitsForTheFenceAndCannotStartAfterIt(bool omitFirstAcknowledgement) =>
        PhoneHomeResumeDuringPreflightAsync(omitFirstAcknowledgement, PreflightStop.Cancel);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task C2584_Completed_operator_stop_fences_preflight_before_resume_cancellation(bool omitFirstAcknowledgement) =>
        PhoneHomeResumeDuringPreflightAsync(omitFirstAcknowledgement, PreflightStop.StopThenCancel);

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public Task C2584_Operator_stop_fences_cardless_standing_resume_in_preflight(bool omitFirstAcknowledgement) =>
        PhoneHomeResumeDuringPreflightAsync(omitFirstAcknowledgement, PreflightStop.Standing);

    [Test]
    public Task C2584_Connected_resume_rejection_retains_workspace_until_fence_acknowledgement() =>
        PhoneHomeResumeDuringPreflightAsync(true, PreflightStop.Connected);

    // The class is serialized. Only the HTTP listener and the runner's store survive a case.
    private static PhoneHomeTestHost? _resumeHost;
    private static string? _resumeDatabase;
    private static FakeTimeProvider? _requestClock;

    private sealed class OperatorClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => (_requestClock ?? TimeProvider.System).GetUtcNow();
    }

    private static async Task<PhoneHomeTestHost> ResumeHostAsync(string database, FakeTimeProvider clock)
    {
        _resumeDatabase = database;
        _requestClock = clock;
        if (_resumeHost is null)
        {
            using var phase = TestTiming.BeginFixturePhase("c2144", TestPhaseKind.HostStartup, "start");
            _resumeHost = await PhoneHomeTestHost.StartAsync(configureServices: services =>
            {
                services.AddScoped(_ => new AppDbContext(TestDbFixture.CreateDbContextOptions(_resumeDatabase!)));
                services.AddSingleton<TimeProvider>(new OperatorClock());
            });
        }
        return _resumeHost;
    }

    [After(Class)]
    public static async Task StopResumeHost()
    {
        if (_resumeHost is null) return;
        using var phase = TestTiming.BeginFixturePhase("c2144", TestPhaseKind.HostShutdown, "stop");
        await _resumeHost.DisposeAsync();
        _resumeHost = null;
    }

    private sealed class ResumeConnection(PhoneHomeScriptedPeer peer, CancellationToken closed, CancellationToken ct)
        : IAsyncDisposable
    {
        public PhoneHomeScriptedPeer Peer => peer;

        public static async Task<ResumeConnection> OpenAsync(PhoneHomeTestHost host, CancellationToken ct,
            RunnerCapabilitiesDto? capabilities = null)
        {
            var peer = await host.ConnectPeerAsync(capabilities: capabilities);
            var live = await host.WaitLiveAsync(epoch: peer.Epoch);
            host.Directory.MarkRecovered(live);
            return new(peer, live.Closed, ct);
        }

        public async ValueTask DisposeAsync()
        {
            var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = closed.Register(() => disconnected.TrySetResult());
            await peer.DisposeAsync();
            await disconnected.Task.WaitAsync(ct);
            _resumeDatabase = null;
            _requestClock = null;
        }
    }

    private const string PendingResume = "Waiting for the session runner to fence the canceled resume generation.";
    private const string RetryPrefix = "pending:resume-fence:";
    private const string RecoveryPrefix = "pending:resume-recovery:";
    private static readonly TimeSpan Epsilon = TimeSpan.FromTicks(10);

    private static string Identity(AgentSession row, Guid? reservation = null) =>
        $"{row.RunnerId}:{row.RunnerStoreId:D}/{row.StartedAt.Ticks}/{row.CardId:D}/{reservation?.ToString("D") ?? "none"}";

    private static IQueryable<AgentIncident> Debts(AppDbContext db, Guid id) =>
        db.AgentIncidents.AsNoTracking().Where(i => i.SessionId == id && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent
            && i.FailureReason!.StartsWith("pending:"));

    private static async Task<List<AttentionItemDto>> WarningsAsync(AppDbContext db, Guid id,
        ISessionRunnerClient local, TimeProvider clock, CancellationToken ct) =>
        (await AttentionServiceFixture.BuildService(local, db: db, timeProvider: clock).GetAsync(ct))
            .Items.Where(i => i.Kind == AttentionKind.SessionStopStuck && i.SessionId == id).ToList();

    private static void AddAdmission(IServiceCollection services)
    {
        services.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
        services.AddScoped<WorkspaceUseAdmission>();
        services.AddScoped<IWorkspaceUseAdmissionStore, WorkspaceUseAdmissionStore>();
    }

    private static async Task<int> SweepAsync(AppDbContext db, ISessionRunnerDirectory directory,
        TimeProvider clock, LaunchFixture fixture, CancellationToken ct) =>
        await SessionReconciliationServiceTests.BuildService(db, directory.Local, new MockEventBus(),
            time: clock, directory: directory, ownership: fixture.Services.GetRequiredService<ILaunchOwnership>(),
            workspaceAdmission: fixture.Services.GetRequiredService<WorkspaceUseAdmission>()).ScanAsync(ct);

    private static async Task CheckTransferAsync(AppDbContext db, AgentSession before, Card claim,
        WorkspaceUseReservation? launch, AgentIncident intent, DateTime now, CancellationToken ct)
    {
        var row = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == before.Id, ct);
        row.Status.ShouldBe(SessionStatus.Failed);
        row.FailureReason.ShouldNotBeNull().ShouldContain("launch fence unconfirmed");
        row.FailureReason.ShouldContain("operator recovery required");
        row.EndedAt.ShouldBe(now);
        row.LastSeenAt.ShouldBe(now);
        row.StartedAt.ShouldBe(before.StartedAt);
        row.RunnerId.ShouldBe(before.RunnerId);
        row.RunnerStoreId.ShouldBe(before.RunnerStoreId);
        row.RunnerCwd.ShouldBe(before.RunnerCwd);
        row.TerminationSource.ShouldBe(before.TerminationSource);
        row.ExitCode.ShouldBe(before.ExitCode, "exit-proof");
        row.ExitSignal.ShouldBe(before.ExitSignal);
        row.ExitStopIntentJson.ShouldBe(before.ExitStopIntentJson);
        var card = await db.Cards.AsNoTracking().SingleAsync(c => c.Id == claim.Id, ct);
        card.BoardColumnId.ShouldBe(claim.BoardColumnId);
        if (claim.OwnerSessionId == row.Id)
        {
            card.OwnerSessionId.ShouldBeNull("claim-cleared");
            card.ConcurrencyToken.ShouldNotBe(claim.ConcurrencyToken);
            card.UpdatedAt.ShouldBe(now);
        }
        else
        {
            card.OwnerSessionId.ShouldBe(claim.OwnerSessionId, "foreign-owner");
            card.ConcurrencyToken.ShouldBe(claim.ConcurrencyToken);
            card.UpdatedAt.ShouldBe(claim.UpdatedAt);
        }
        var recovery = await Debts(db, row.Id).SingleAsync(ct);
        recovery.Id.ShouldBe(intent.Id);
        recovery.CreatedAt.ShouldBe(intent.CreatedAt);
        recovery.FailureReason.ShouldBe(intent.FailureReason!.Replace(RetryPrefix, RecoveryPrefix));
        var reservations = db.WorkspaceUseReservations.AsNoTracking();
        if (launch is not null)
        {
            var old = await reservations.SingleAsync(r => r.Id == launch.Id, ct);
            old.Active.ShouldBeFalse("launch-ended");
            old.ReleasedAt.ShouldBe(now);
        }
        var fence = await reservations.SingleAsync(r => r.Id == intent.Id, ct);
        fence.Active.ShouldBeTrue();
        fence.Kind.ShouldBe(WorkspaceReservationKind.HistoricalFence);
        fence.TaskId.ShouldBeNull();
        fence.SessionId.ShouldBeNull();
        fence.RetirementId.ShouldBeNull();
        fence.CanonicalPath.ShouldBe(launch?.CanonicalPath ?? row.Cwd);
        fence.SourceFullRef.ShouldBe("");
        fence.CommonDirectory.ShouldBe(fence.CanonicalPath);
        fence.ReleasedAt.ShouldBeNull();
    }

    [Test, Timeout(35_000)]
    public Task C2144_ResumeNeverAcknowledged(CancellationToken ct) =>
        PhoneHomeResumeDuringPreflightAsync(true, PreflightStop.Never, ct);

    [Test, Timeout(35_000)]
    [Arguments(false)]
    [Arguments(true)]
    public Task C2144_RepairReleaseDuringPreflight(bool replay, CancellationToken ct) =>
        PhoneHomeResumeDuringPreflightAsync(true, replay ? PreflightStop.ReplayRelease : PreflightStop.Release, ct);

    private enum PreflightStop { Cancel, StopThenCancel, Connected, Standing, Never, Rebind, Supersede, Release, ReplayRelease }

    private static async Task PhoneHomeResumeDuringPreflightAsync(bool omitFirstAcknowledgement, PreflightStop scenario,
        CancellationToken testToken = default, string? connection = null)
    {
        var standing = scenario == PreflightStop.Standing;
        var operatorStop = scenario is PreflightStop.StopThenCancel or PreflightStop.Connected or PreflightStop.Standing;
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(testToken);
        guard.CancelAfter(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        // Direct release timestamps its intent with wall time. Keep this launch strictly earlier.
        var ordinary = scenario is PreflightStop.Release or PreflightStop.ReplayRelease;
        var clock = new FakeTimeProvider(DateTime.UtcNow.Date.AddDays(ordinary ? -1 : 1));
        await using var database = connection is null ? await TestDbFixture.CreateIsolatedSchemaAsync() : null;
        var dbName = connection ?? database!.ConnectionString;
        var host = await ResumeHostAsync(dbName, clock);
        await using var link = await ResumeConnection.OpenAsync(host, ct);
        var peer = link.Peer;
        var factory = new Antiphon.Server.Infrastructure.Agents.Pty.AgentProtocolAdapterFactory(
            Options.Create(new AgentRegistrySettings()), host.Local, directory: host.Directory);
        await using var fixture = await LaunchFixture.CreateAsync(new FakeAgentProtocolAdapter(), _ => { }, services =>
        {
            services.AddSingleton<ISessionRunnerDirectory>(host.Directory);
            services.AddSingleton<IAgentProtocolAdapterFactory>(factory);
            AddAdmission(services);
        }, dbName, clock);
        Guid? cardId = standing ? null : await fixture.PrepareDirectResumeAsync();
        await using var db = fixture.CreateObserverContext();

        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sessions = db.AgentSessions.AsNoTracking().Where(s => s.Id == fixture.SessionId);
        if (standing)
        {
            // The standing Start API has published a new generation for the same conversation.
            var next = SessionGeneration.Next((await sessions.SingleAsync(ct)).StartedAt, DateTime.UtcNow);
            await sessions.ExecuteUpdateAsync(u => u
                .SetProperty(s => s.StandingAgentId, fixture.AgentId)
                .SetProperty(s => s.StartedAt, next), ct);
        }
        if (ordinary)
            await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, clock.GetUtcNow().UtcDateTime.AddMinutes(-1)), ct);
        await sessions.ExecuteUpdateAsync(u => u
            .SetProperty(s => s.RunnerId, host.AllowedRunnerId)
            .SetProperty(s => s.RunnerStoreId, host.StoreId)
            .SetProperty(s => s.RunnerCwd, "/work"), ct);
        var cards = db.Cards.AsNoTracking().Where(c => c.Id == cardId);
        var reservations = db.WorkspaceUseReservations.AsNoTracking().Where(r => r.SessionId == fixture.SessionId);

        if (scenario == PreflightStop.Never)
        {
            await db.Agents.Where(a => a.Id == fixture.AgentId).ExecuteUpdateAsync(u => u
                .SetProperty(a => a.Status, AgentStatus.Stopped).SetProperty(a => a.PersistentSessionId, (string?)null), ct);
            var column = await db.BoardColumns.Where(c => c.IsActive && !c.IsTerminal
                && cards.Any(card => card.BoardId == c.BoardId)).FirstAsync(ct);
            await cards.ExecuteUpdateAsync(u => u.SetProperty(c => c.BoardColumnId, column.Id)
                .SetProperty(c => c.AutoDispatchHeldAt, (DateTime?)null), ct);
            fixture.Services.GetRequiredService<AppDbContext>().ChangeTracker.Clear();
        }

        var auth = new HeldResumeProviderProbe();
        var runner = new ResumePreflightRunner();
        var dispatcher = new PhoneHomeCommandDispatcher(runner, new PhoneHomeSettings
        {
            AllowedCwd = "/work", RunnerId = host.AllowedRunnerId, ClaudeAuthProbeEnabled = true,
            CapacityStatePath = Path.Combine(fixture.Workspace, "capacity"),
            LaunchGenerationsPath = Path.Combine(fixture.Workspace, "generations"),
        }, auth);
        var stopAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopAttempts = 0;
        List<AgentIncident> atSend = [];
        var proofs = new List<RunnerKillGenerationResult>();
        peer.SilentFor(PhoneHomeOperation.Launch);
        peer.ReplyAsync = async frame =>
        {
            if (ordinary && frame.Operation == PhoneHomeOperation.ReleaseSlot)
                return await dispatcher.DispatchAsync(frame, ct);
            if (frame.Operation != PhoneHomeOperation.KillGeneration)
                return null;
            var reply = await dispatcher.DispatchAsync(frame, ct);
            var result = reply.Payload!.Value.Deserialize<RunnerKillGenerationResult>(PhoneHomeFraming.Json)!;
            proofs.Add(result);
            if (stopAttempts == 0)
            {
                await using var observer = fixture.CreateObserverContext();
                atSend = await Debts(observer, fixture.SessionId).ToListAsync(ct);
            }
            stopAnswered.TrySetResult();
            await releaseAck.Task.WaitAsync(ct);
            if ((++stopAttempts == 1 && omitFirstAcknowledgement) || scenario == PreflightStop.Never)
            {
                reply = reply with { Payload = JsonSerializer.SerializeToElement(
                    result with { LaunchFenced = false }, PhoneHomeFraming.Json) };
            }
            return reply;
        };

        var service = fixture.Services.GetRequiredService<AgentSessionService>();
        var spec = new AgentLaunchSpec("claude", AgentKind.ClaudeCode, "claude", [],
            new Dictionary<string, string>(), fixture.Workspace, 120, 30);
        Task resume = standing
            ? service.LaunchInteractiveAsync(fixture.SessionId, fixture.AgentId, spec, null, true, null,
                caller.Token, acceptedGeneration: (await sessions.SingleAsync(ct)).StartedAt)
            : service.ResumeAsync(fixture.SessionId, spec, AgentSessionResumeMode.New, caller.Token);
        Task<PhoneHomeFrame>? pendingLaunch = null;
        try
        {
            var launch = await peer.WaitForAsync(PhoneHomeOperation.Launch, TimeSpan.FromSeconds(10)).WaitAsync(ct);
            pendingLaunch = dispatcher.DispatchAsync(launch, ct);
            await auth.Entered.Task.WaitAsync(ct);
            var starting = await sessions.SingleAsync(ct);
            var generation = starting.StartedAt;
            var request = launch.Payload!.Value.Deserialize<RunnerLaunchRequest>(PhoneHomeFraming.Json)!;
            request.AcceptedStartedAt.ShouldBe(generation);
            if (standing)
            {
                starting.Status.ShouldBe(SessionStatus.Starting);
                starting.StandingAgentId.ShouldBe(fixture.AgentId);
                starting.CardId.ShouldBeNull();
                starting.WorktreeId.ShouldBeNull();
                request.Args.ShouldContain("--resume");
            }
            var reservation = await reservations.SingleAsync(ct);
            reservation.Active.ShouldBeTrue();

            clock.Advance(TimeSpan.FromSeconds(1));
            var canceled = clock.GetUtcNow().UtcDateTime;
            if (ordinary)
            {
                starting.Status.ShouldBe(SessionStatus.Starting);
                HttpStatusCode? status = null;
                if (scenario == PreflightStop.Release)
                {
                    using var response = await host.PostOperatorAsync(
                        $"/api/session-runners/{host.AllowedRunnerId}/slots/{starting.Id:D}/release",
                        new RunnerSlotReleaseRequest("ordinary release in preflight"),
                        OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath));
                    status = response.StatusCode;
                }
                else
                {
                    // A previously sent release lost its response. Empty inventory can settle its audit only.
                    // The same sweep must still stop a normal Running session on that runner.
                    var running = new AgentSession
                    {
                        Id = Guid.NewGuid(), Status = SessionStatus.Running, AgentKind = starting.AgentKind,
                        CreatedAt = generation, StartedAt = generation, LastSeenAt = generation, Cwd = starting.Cwd,
                        RunnerId = starting.RunnerId, RunnerStoreId = starting.RunnerStoreId, RunnerCwd = starting.RunnerCwd,
                    };
                    db.Add(running);
                    db.Add(Obligation(running.Id, "pending:" + host.AllowedRunnerId, generation + Epsilon));
                    db.Add(Obligation(starting.Id, "pending:" + host.AllowedRunnerId, generation + Epsilon));
                    await db.SaveChangesAsync(ct);
                    await using var sweep = fixture.CreateObserverContext();
                    (await RunnerSlotService.ReconcilePendingReleasesAsync(host.Directory, new RunnerSlotStore(sweep),
                        new EfUnitOfWork(sweep), ct, clock)).ShouldBe([starting.Id, running.Id], ignoreOrder: true);
                    (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == running.Id, ct))
                        .Status.ShouldBe(SessionStatus.Stopped, "ordinary-running-audit");
                }
                var audit = await db.AgentIncidents.AsNoTracking().SingleAsync(i => i.SessionId == starting.Id
                    && i.Kind == AgentIncidentKind.RunnerSlotReleaseIntent, ct);
                audit.CreatedAt.ShouldBeGreaterThan(generation);
                (await sessions.SingleAsync(ct)).Status.ShouldBe(SessionStatus.Starting, "preflight-audit");
                if (scenario == PreflightStop.Release)
                {
                    status.ShouldBe(HttpStatusCode.Conflict);
                    audit.FailureReason.ShouldNotBeNull().ShouldStartWith("failed:");
                }
                else
                {
                    audit.FailureReason.ShouldBe("reconciled");
                    (await db.AgentIncidents.CountAsync(i => i.SessionId == starting.Id
                        && i.Kind == AgentIncidentKind.RunnerSlotForceReleased, ct)).ShouldBe(1);
                }
            }
            if (scenario == PreflightStop.Never)
                fixture.Services.GetRequiredService<AppDbContext>().Cards.Local.Single(c => c.Id == cardId).Title = "unsaved";
            if (operatorStop)
            {
                // A different request completes while the original launch is still in provider preflight.
                releaseAck.TrySetResult();
                await using var stop = fixture.Services.CreateAsyncScope();
                await stop.ServiceProvider.GetRequiredService<AgentSessionService>()
                    .KillAsync(fixture.SessionId, SessionTerminationSource.OperatorRequest, ct);
                stopAttempts.ShouldBe(1);
                resume.IsCompleted.ShouldBeFalse();
                if (scenario == PreflightStop.StopThenCancel)
                {
                    clock.Advance(TimeSpan.FromSeconds(1));
                    caller.Cancel();
                    await Should.ThrowAsync<OperationCanceledException>(resume.WaitAsync(ct));
                    if (omitFirstAcknowledgement)
                        (await sessions.SingleAsync(ct)).Status.ShouldBe(SessionStatus.Stopping,
                            "Missing alone cannot settle a launch that has not reached admission");
                }
            }
            else
            {
                caller.Cancel();
                await stopAnswered.Task.WaitAsync(ct);
                resume.IsCompleted.ShouldBeFalse("cancellation cleanup still owes the runner's acknowledgement");
                (await cards.SingleAsync(ct)).OwnerSessionId.ShouldBe(fixture.SessionId);
                (await reservations.SingleAsync(r => r.Id == reservation.Id, ct)).Active.ShouldBeTrue();
            }

            if (scenario == PreflightStop.Rebind)
                await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.RunnerStoreId, Guid.NewGuid()), ct);
            Guid? successor = null;
            if (scenario == PreflightStop.Supersede)
            {
                await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, generation + Epsilon), ct);
                successor = Guid.NewGuid();
                db.Add(Launch(starting, reservation.CanonicalPath, successor.Value));
                await db.SaveChangesAsync(ct);
            }
            auth.Release.TrySetResult();
            var attemptedLaunch = await pendingLaunch.WaitAsync(ct);
            releaseAck.TrySetResult();
            if (!operatorStop)
                await Should.ThrowAsync<OperationCanceledException>(resume.WaitAsync(ct));

            runner.StartCalls.ShouldBe(0, "the stop completed while the launch was still in runner preflight");
            attemptedLaunch.Kind.ShouldBe(PhoneHomeFrameKind.Error);
            attemptedLaunch.ErrorCode.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
            if (scenario is PreflightStop.Rebind or PreflightStop.Supersede)
            {
                (await reservations.SingleAsync(r => r.Id == reservation.Id, ct)).Active
                    .ShouldBe(scenario == PreflightStop.Rebind, "caller-snapshot");
                if (successor.HasValue)
                    (await reservations.SingleAsync(r => r.Id == successor, ct)).Active.ShouldBeTrue();
                (await cards.SingleAsync(ct)).OwnerSessionId.ShouldBe(starting.Id);
                return;
            }
            if (scenario is PreflightStop.Connected or PreflightStop.Standing)
            {
                await peer.EmitAsync(attemptedLaunch);
                var rejection = await Should.ThrowAsync<ConflictException>(resume.WaitAsync(ct));
                rejection.Code.ShouldBe(PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted);
            }
            if (scenario == PreflightStop.Never)
            {
                var ownership = fixture.Services.GetRequiredService<ILaunchOwnership>();
                ownership.Owns(starting.Id).ShouldBeFalse();
                var store = new OrchestratorStore(db, Options.Create(new OrchestratorSettings()));
                async Task<bool> CandidateAsync() =>
                    (await store.ReadEligibleCandidatesAsync(clock.GetUtcNow().UtcDateTime,
                        [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping], ct))
                        .Any(c => c.CardId == cardId);
                async Task<int> ScanAsync()
                {
                    await using var fresh = fixture.CreateObserverContext();
                    return await SweepAsync(fresh, host.Directory, clock, fixture, ct);
                }

                clock.Advance(TimeSpan.FromMinutes(5));
                var boundary = await WarningsAsync(db, starting.Id, host.Local, clock, ct);
                clock.Advance(Epsilon);
                var warnings = await WarningsAsync(db, starting.Id, host.Local, clock, ct);
                var activity = clock.GetUtcNow().UtcDateTime;
                await new AgentSessionRuntimeStore(db).RecordActivityAsync(starting.Id, activity);
                await ScanAsync();
                var afterActivity = stopAttempts;
                clock.SetUtcNow(canceled.AddMinutes(10) - Epsilon);
                await ScanAsync();
                var before = await sessions.SingleAsync(ct);
                var claim = await cards.SingleAsync(ct);
                var held = await reservations.SingleAsync(r => r.Id == reservation.Id, ct);
                var eligible = await CandidateAsync();
                var debt = await Debts(db, starting.Id).SingleOrDefaultAsync(ct);
                var beforeDeadline = stopAttempts;
                clock.Advance(Epsilon);
                var corrections = await ScanAsync();
                var due = await sessions.SingleAsync(ct);
                due.Status.ShouldBe(SessionStatus.Failed, "deadline-state");
                atSend.Count.ShouldBe(1, "intent-at-send");
                var intent = atSend.Single();
                intent.FailureReason.ShouldBe(RetryPrefix + Identity(starting, reservation.Id), "first-admission");
                intent.CreatedAt.ShouldBe(canceled);
                debt.ShouldNotBeNull().Id.ShouldBe(intent.Id);
                debt.CreatedAt.ShouldBe(canceled);
                claim.Title.ShouldNotBe("unsaved");
                claim.OwnerSessionId.ShouldBe(starting.Id);
                held.Active.ShouldBeTrue();
                held.ReleasedAt.ShouldBeNull();
                eligible.ShouldBeFalse();
                before.Status.ShouldBe(SessionStatus.Stopping);
                before.FailureReason.ShouldBe(PendingResume);
                before.LastSeenAt.ShouldBe(activity);
                before.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
                boundary.ShouldBeEmpty();
                warnings.Count.ShouldBe(1);
                afterActivity.ShouldBe(2);
                beforeDeadline.ShouldBe(3);
                stopAttempts.ShouldBe(beforeDeadline);
                await CheckTransferAsync(db, before, claim, reservation, intent, canceled.AddMinutes(10), ct);
                corrections.ShouldBe(1);
                (await CandidateAsync()).ShouldBeTrue();
                clock.Advance(TimeSpan.FromSeconds(15));
                (await ScanAsync()).ShouldBe(0);
                stopAttempts.ShouldBe(beforeDeadline);
                CheckRequests();
                return;
            }

            if (standing)
                atSend.ShouldBeEmpty();
            else
            {
                var first = atSend.Single();
                first.CreatedAt.ShouldBe(canceled);
                first.FailureReason.ShouldBe(RetryPrefix + Identity(starting, operatorStop ? null : reservation.Id));
                if (omitFirstAcknowledgement)
                {
                    var retained = await Debts(db, starting.Id).SingleAsync(ct);
                    retained.CreatedAt.ShouldBe(canceled, "stop-clock");
                    retained.Id.ShouldBe(first.Id);
                }
            }
            if (omitFirstAcknowledgement)
            {
                var pending = await sessions.SingleAsync(ct);
                pending.Status.ShouldBe(SessionStatus.Stopping);
                pending.StartedAt.ShouldBe(generation);
                pending.RunnerId.ShouldBe(host.AllowedRunnerId);
                pending.RunnerStoreId.ShouldBe(host.StoreId);
                if (!standing)
                    (await cards.SingleAsync(ct)).OwnerSessionId.ShouldBe(fixture.SessionId);
                var held = await reservations.SingleAsync(r => r.Id == reservation.Id, ct);
                held.Active.ShouldBeTrue("rejection-launch");
                held.ReleasedAt.ShouldBeNull();
                if (standing) clock.Advance(TimeSpan.FromMinutes(11));

                await using var sweep = fixture.Services.CreateAsyncScope();
                var orchestrator = sweep.ServiceProvider.GetRequiredService<OrchestratorService>();
                orchestrator.Pause();
                (await orchestrator.PollTickAsync(ct)).Reconciled.ShouldBe(0);

                var reconciliationDb = sweep.ServiceProvider.GetRequiredService<AppDbContext>();
                await SweepAsync(reconciliationDb, host.Directory, clock, fixture, ct);
            }
            stopAttempts.ShouldBe(omitFirstAcknowledgement ? 2 : 1, "cardless-attempts");
            CheckRequests();
            void CheckRequests()
            {
                host.Directory.GetLiveStoreId(host.AllowedRunnerId).ShouldBe(host.StoreId);
                peer.RequestCount(PhoneHomeOperation.ReleaseSlot).ShouldBe(0, "plain-release");
                proofs.Count.ShouldBe(stopAttempts);
                foreach (var proof in proofs)
                {
                    proof.LaunchFenced.ShouldBeTrue();
                    proof.SessionId.ShouldBe(starting.Id);
                }
                foreach (var kill in peer.Incoming.Where(f => f.Operation == PhoneHomeOperation.KillGeneration))
                {
                    var target = kill.Payload!.Value.Deserialize<RunnerKillGenerationRequest>(PhoneHomeFraming.Json)!;
                    target.PreventLaunch.ShouldBeTrue();
                    target.ExpectedAcceptedStartedAt.ShouldBe(generation);
                    kill.Payload.Value.GetProperty("sessionId").GetGuid().ShouldBe(starting.Id);
                }
            }
            var stopped = await sessions.SingleAsync(ct);
            stopped.Status.ShouldBe(SessionStatus.Stopped);
            stopped.FailureReason.ShouldBeNull();
            if (operatorStop)
                stopped.TerminationSource.ShouldBe(SessionTerminationSource.OperatorRequest);
            if (standing)
                (await db.Agents.AsNoTracking().SingleAsync(a => a.Id == fixture.AgentId, ct)).Status.ShouldBe(AgentStatus.Stopped);
            else
                (await cards.SingleAsync(ct)).OwnerSessionId.ShouldBeNull();
            var released = await reservations.SingleAsync(r => r.Id == reservation.Id, ct);
            released.Active.ShouldBeFalse();
            released.ReleasedAt.ShouldNotBeNull();
            (await Debts(db, starting.Id).CountAsync(ct)).ShouldBe(0, "proof-debt");
            (await db.WorkspaceUseReservations.AsNoTracking().AnyAsync(r =>
                r.Kind == WorkspaceReservationKind.HistoricalFence && r.CanonicalPath == reservation.CanonicalPath, ct))
                .ShouldBeFalse();
        }
        finally
        {
            caller.Cancel();
            auth.Release.TrySetResult();
            releaseAck.TrySetResult();
            if (pendingLaunch is not null)
                await pendingLaunch;
            try { await resume.WaitAsync(ct); }
            catch (OperationCanceledException) { }
            catch (ConflictException ex) when (ex.Code == PhoneHomeProblemTypes.SessionGenerationAlreadyAccepted) { }
        }
    }

    private static WorkspaceUseReservation Launch(AgentSession session, string path, Guid id) => new()
    {
        Id = id, CanonicalPath = path, CommonDirectory = path, SourceFullRef = "refs/heads/a",
        SessionId = session.Id, Kind = WorkspaceReservationKind.Launch, CreatedAt = session.StartedAt,
    };

    private static AgentIncident Obligation(Guid session, string marker, DateTime created) => new()
    {
        Id = Guid.NewGuid(), Kind = AgentIncidentKind.RunnerSlotReleaseIntent, SessionId = session,
        FailureReason = marker, Message = "Resume cancellation", CreatedAt = created,
    };

    private sealed record PendingLaunch(AgentSession Row, Card Claim, WorkspaceUseReservation? Launch, AgentIncident Intent)
    {
        public Guid Id => Row.Id;
        public DateTime Deadline => Intent.CreatedAt.AddMinutes(10);
    }

    private sealed class ResumeWorld(string database, LaunchFixture fixture, FakeTimeProvider clock, CancellationToken ct)
    {
        public readonly FakeRunner Client = new();
        public DateTime Now => clock.GetUtcNow().UtcDateTime;
        public ISessionRunnerDirectory Directory => new SingleRunnerDirectory(Client, Runner);
        public string Runner { get; set; } = "original";
        public AppDbContext Open(params IInterceptor[] interceptors) =>
            new(TestDbFixture.CreateDbContextOptions(database, interceptors));

        public async Task<int> ScanAsync(ISessionRunnerDirectory? directory = null, IInterceptor? barrier = null,
            CancellationToken? token = null)
        {
            await using var db = barrier is null ? Open() : Open(barrier);
            return await SweepAsync(db, directory ?? Directory, clock, fixture, token ?? ct);
        }

        public async Task<RunnerSlotIntentHistoryDto> CloseAsync(AgentIncident intent, IInterceptor? barrier = null)
        {
            await using var db = barrier is null ? Open() : Open(barrier);
            return await RunnerSlotService.CloseIntentAsync(new RunnerSlotStore(db), intent.Id, "operator",
                $"Old process isolated. Case {intent.Id:D}", clock, ct);
        }

        private Card? _template;
        private int _number = 100;
        public async Task<PendingLaunch> SeedAsync(DateTime? since = null, bool legacy = false,
            bool admitted = true, bool foreign = false, bool useCwd = false)
        {
            var start = since ?? Now;
            await using var db = Open();
            if (_template is null)
            {
                var first = await fixture.PrepareDirectResumeAsync();
                _template = await db.Cards.AsNoTracking().SingleAsync(c => c.Id == first, ct);
                await db.Agents.Where(a => a.Id == fixture.AgentId).ExecuteUpdateAsync(u => u
                    .SetProperty(a => a.Status, AgentStatus.Stopped)
                    .SetProperty(a => a.PersistentSessionId, (string?)null), ct);
            }
            var claim = new Card
            {
                Id = Guid.NewGuid(), BoardId = _template.BoardId, BoardColumnId = _template.BoardColumnId,
                Identifier = $"CARD-{++_number:D4}", Title = "Pending", CreatedAt = start, UpdatedAt = start,
            };
            var row = new AgentSession
            {
                Id = Guid.NewGuid(), CardId = claim.Id, AgentKind = AgentKind.ClaudeCode, Cwd = fixture.Workspace,
                CreatedAt = start.AddMinutes(-2), StartedAt = start.AddMinutes(-1), LastSeenAt = start,
                Status = SessionStatus.Stopping, FailureReason = PendingResume, RunnerId = Runner,
                RunnerStoreId = Guid.NewGuid(), RunnerCwd = "/remote", TerminationSource = SessionTerminationSource.OperatorRequest,
            };
            db.AddRange(claim, row);
            var launch = admitted ? Launch(row, useCwd ? row.Cwd : Path.Combine(row.Cwd, row.Id.ToString("N")), Guid.NewGuid()) : null;
            if (launch is not null) db.Add(launch);
            var intent = Obligation(row.Id, RetryPrefix + Identity(row, legacy ? null : launch?.Id), start);
            if (!legacy) db.Add(intent);
            await db.SaveChangesAsync(ct);
            claim.OwnerSessionId = foreign ? fixture.SessionId : row.Id;
            await db.SaveChangesAsync(ct);
            return new(row, claim, launch, intent);
        }
    }

    private static async Task<LaunchFixture> SeedFixtureAsync(string database, TimeProvider clock,
        ISessionRunnerDirectory? directory = null, IInterceptor? interceptor = null) =>
        await LaunchFixture.CreateAsync(new FakeAgentProtocolAdapter(),
            b => { if (interceptor is not null) b.AddInterceptors(interceptor); },
            services =>
            {
                AddAdmission(services);
                if (directory is not null) services.AddSingleton(directory);
            }, database, clock);

    [Test, Timeout(35_000)]
    public async Task C2144_RepairReplacementLaunch(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider(DateTime.UtcNow.Date.AddDays(1));
        var host = await ResumeHostAsync(database.ConnectionString, clock);
        await using var link = await ResumeConnection.OpenAsync(host, ct);
        await using var fixture = await LaunchFixture.CreateAsync(new FakeAgentProtocolAdapter(), _ => { }, services =>
        {
            services.AddSingleton<ISessionRunnerDirectory>(host.Directory);
            services.AddSingleton<IAgentProtocolAdapterFactory>(new Antiphon.Server.Infrastructure.Agents.Pty.AgentProtocolAdapterFactory(
                Options.Create(new AgentRegistrySettings()), host.Local, directory: host.Directory));
            AddAdmission(services);
        }, database.ConnectionString, clock);
        var card = await fixture.PrepareDirectResumeAsync();
        await using var db = fixture.CreateObserverContext();
        var original = Guid.NewGuid();
        var rows = db.AgentSessions.AsNoTracking().Where(s => s.Id == fixture.SessionId);
        await rows.ExecuteUpdateAsync(u => u.SetProperty(s => s.RunnerId, host.AllowedRunnerId)
            .SetProperty(s => s.RunnerStoreId, original).SetProperty(s => s.RunnerCwd, "/work"), ct);
        original.ShouldNotBe(host.StoreId);
        host.Directory.GetLiveStoreId(host.AllowedRunnerId).ShouldBe(host.StoreId);
        (await host.Directory.GetInventoryAsync(host.AllowedRunnerId, ct)).ShouldBeOfType<RunnerInventory.Available>()
            .Sessions.ShouldBeEmpty();
        // Reject an unexpected Launch immediately so the assertion never depends on readiness timing.
        link.Peer.Reply = frame => frame.Operation is PhoneHomeOperation.Launch or PhoneHomeOperation.LaunchPlatformConstrained
            ? new(PhoneHomeFrameKind.Error, frame.Epoch, frame.RequestId, frame.Operation,
                ErrorCode: "unexpected_launch", ErrorDetail: "Wrong store", StatusCode: 409) : null;
        var refusal = await Should.ThrowAsync<ConflictException>(fixture.ResumeDirectAsync(ct));
        link.Peer.Launches.Count.ShouldBe(0, "replacement-launch");
        refusal.Code.ShouldBe("runner_store_changed");
        link.Peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0);
        (await rows.SingleAsync(ct)).RunnerStoreId.ShouldBe(original);
        (await db.Cards.SingleAsync(c => c.Id == card, ct)).OwnerSessionId.ShouldBeNull();
        (await Debts(db, fixture.SessionId).AnyAsync(ct)).ShouldBeFalse();
    }

    [Test, Timeout(35_000)]
    public async Task C2144_RepairColonRunner(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider();
        await using var fixture = await SeedFixtureAsync(database.ConnectionString, clock);
        var w = new ResumeWorld(database.ConnectionString, fixture, clock, ct) { Runner = "rack:west" };
        var subject = await w.SeedAsync();
        await using var db = w.Open();
        async Task CheckPageAsync(string prefix)
        {
            var store = new RunnerSlotStore(db);
            var page = await RunnerSlotService.ListPendingIntentsAsync(store, w.Runner, subject.Id, null, 10, ct);
            page.Intents.Single().FailureReason.ShouldBe(prefix + Identity(subject.Row, subject.Launch!.Id));
            (await RunnerSlotService.ListPendingIntentsAsync(store, "rack", subject.Id, null, 10, ct)).Intents.ShouldBeEmpty();
        }
        await CheckPageAsync(RetryPrefix);
        await w.ScanAsync();
        w.Client.Cancellations.Count.ShouldBe(1, "colon-retry");
        w.Client.Cancellations.Single().ShouldBe((subject.Id, subject.Row.StartedAt, subject.Row.RunnerStoreId!.Value));
        clock.SetUtcNow(subject.Deadline);
        (await w.ScanAsync()).ShouldBe(1);
        w.Client.Cancellations.Count.ShouldBe(1);
        await CheckPageAsync(RecoveryPrefix);
        await CheckTransferAsync(db, subject.Row, subject.Claim, subject.Launch, subject.Intent, w.Now, ct);
        var closed = await w.CloseAsync(subject.Intent);
        closed.FailureReason!.ShouldStartWith("closed:" + RecoveryPrefix + Identity(subject.Row, subject.Launch!.Id));
        (await Debts(db, subject.Id).AnyAsync(ct)).ShouldBeFalse();
        (await db.WorkspaceUseReservations.SingleAsync(r => r.Id == subject.Intent.Id, ct)).Active.ShouldBeFalse();
    }

    [Test, Timeout(35_000)]
    [Arguments("replacement")]
    [Arguments("unavailable")]
    [Arguments("retired")]
    public async Task C2144_ResumeUnavailableOwner(string mode, CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider();
        await using var fixture = await SeedFixtureAsync(database.ConnectionString, clock);
        var w = new ResumeWorld(database.ConnectionString, fixture, clock, ct);
        var host = mode == "replacement" ? await ResumeHostAsync(database.ConnectionString, clock) : null;
        await using var link = host is null ? null : await ResumeConnection.OpenAsync(host, ct);
        if (host is not null) w.Runner = host.AllowedRunnerId;
        var subject = await w.SeedAsync(legacy: true);
        await using var db = w.Open();
        var sessions = db.AgentSessions.AsNoTracking();
        var rows = sessions.Where(s => s.Id == subject.Id);
        var original = await sessions.SingleAsync(s => s.Id == fixture.SessionId, ct);
        var launches = db.WorkspaceUseReservations.AsNoTracking().Where(r => r.Id == subject.Launch!.Id);
        clock.Advance(TimeSpan.FromMinutes(4));
        w.Client.OnCancelLaunch = _ => throw new HttpRequestException("disconnected");
        await w.ScanAsync();
        var first = await Debts(db, subject.Id).SingleOrDefaultAsync(ct);
        await new AgentSessionRuntimeStore(db).RecordActivityAsync(subject.Id, w.Now);
        var touched = await rows.SingleAsync(ct);
        SessionStatus? atList = null;
        var absent = new SingleRunnerDirectory(w.Client);
        w.Client.OnList = async token =>
        {
            if (w.Now == subject.Deadline)
                atList = (await rows.SingleAsync(token)).Status;
        };
        w.Client.ListError = new HttpRequestException("offline");
        ISessionRunnerDirectory owner = host is not null ? host.Directory : mode == "retired" ? absent : w.Directory;
        clock.SetUtcNow(subject.Deadline - Epsilon);
        await w.ScanAsync(owner);
        var pending = await rows.SingleAsync(ct);
        var held = await launches.SingleAsync(ct);
        var claim = await db.Cards.AsNoTracking().SingleAsync(c => c.Id == subject.Claim.Id, ct);
        clock.Advance(Epsilon);
        var changes = await w.ScanAsync(owner);
        (await rows.SingleAsync(ct)).Status.ShouldBe(SessionStatus.Failed, "offline-state");
        if (host is not null)
        {
            host.Directory.GetLiveStoreId(w.Runner).ShouldBe(host.StoreId);
            subject.Row.RunnerStoreId.ShouldNotBe(host.StoreId);
            (await host.Directory.GetInventoryAsync(w.Runner, ct)).ShouldBeOfType<RunnerInventory.Available>();
            link!.Peer.RequestCount(PhoneHomeOperation.KillGeneration).ShouldBe(0, "foreign-send");
        }
        if (mode == "unavailable") atList.ShouldBe(SessionStatus.Failed, "before-list");
        w.Client.Cancellations.Single().ShouldBe((subject.Id, subject.Row.StartedAt, subject.Row.RunnerStoreId!.Value));
        first.ShouldNotBeNull().CreatedAt.ShouldBe(subject.Intent.CreatedAt);
        first.FailureReason.ShouldBe(subject.Intent.FailureReason);
        pending.Status.ShouldBe(SessionStatus.Stopping);
        pending.LastSeenAt.ShouldBe(touched.LastSeenAt);
        touched.LastSeenAt.ShouldBe(subject.Intent.CreatedAt.AddMinutes(4));
        held.Active.ShouldBeTrue();
        claim.OwnerSessionId.ShouldBe(subject.Id);
        changes.ShouldBe(1);
        await CheckTransferAsync(db, subject.Row, subject.Claim, subject.Launch, first, w.Now, ct);
        clock.Advance(TimeSpan.FromSeconds(15));
        (await w.ScanAsync(owner)).ShouldBe(0);
        (await sessions.SingleAsync(s => s.Id == fixture.SessionId, ct)).LastSeenAt.ShouldBe(original.LastSeenAt);

        w.Client.ListError = null;
        w.Client.OnList = null;
        w.Client.OnCancelLaunch = null;
        w.Client.Cancellations.Clear();
        if (mode == "retired")
        {
            var owned = await w.SeedAsync();
            var ownership = fixture.Services.GetRequiredService<ILaunchOwnership>();
            ownership.TryRegister(owned.Id, owned.Row.StartedAt).ShouldBeTrue();
            try
            {
                await w.ScanAsync();
                clock.SetUtcNow(owned.Deadline);
                await w.ScanAsync();
                (await sessions.SingleAsync(s => s.Id == owned.Id, ct)).Status.ShouldBe(SessionStatus.Stopping, "owner-held");
            }
            finally { ownership.Unregister(owned.Id); }
            (await w.ScanAsync(absent)).ShouldBe(1);
            await CheckTransferAsync(db, owned.Row, owned.Claim, owned.Launch, owned.Intent, w.Now, ct);

            var ambiguous = await w.SeedAsync(w.Now.AddMinutes(-12), legacy: true);
            var invalid = await w.SeedAsync(w.Now.AddMinutes(-11));
            db.Add(Launch(ambiguous.Row, fixture.Workspace, Guid.NewGuid()));
            await db.SaveChangesAsync(ct);
            var missingStore = invalid.Intent.FailureReason!.Replace(invalid.Row.RunnerStoreId.ToString()!, "");
            await Debts(db, invalid.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.FailureReason, missingStore), ct);
            await w.ScanAsync();
            foreach (var unresolved in new[] { ambiguous, invalid })
            {
                (await sessions.SingleAsync(s => s.Id == unresolved.Id, ct)).Status.ShouldBe(SessionStatus.Stopping, "ambiguous-state");
                (await db.Cards.AsNoTracking().SingleAsync(c => c.Id == unresolved.Claim.Id, ct)).OwnerSessionId.ShouldBe(unresolved.Id);
                (await Debts(db, unresolved.Id).CountAsync(ct)).ShouldBe(1);
                (await WarningsAsync(db, unresolved.Id, w.Client, clock, ct)).Count.ShouldBe(1);
            }
            w.Client.Cancellations.ShouldBeEmpty();
            (await db.WorkspaceUseReservations.CountAsync(r => r.Active && r.SessionId == ambiguous.Id, ct)).ShouldBe(2);
        }
        if (mode != "unavailable") return;

        var overdue = await w.SeedAsync(w.Now.AddMinutes(-15), legacy: true, admitted: false);
        var future = await w.SeedAsync(w.Now.AddMinutes(1), legacy: true);
        var initialized = w.Now;
        (await w.ScanAsync(absent)).ShouldBe(1);
        var oldDebt = await Debts(db, overdue.Id).SingleAsync(ct);
        oldDebt.CreatedAt.ShouldBe(overdue.Intent.CreatedAt);
        overdue.Intent.Id = oldDebt.Id;
        await CheckTransferAsync(db, overdue.Row, overdue.Claim, null, overdue.Intent, w.Now, ct);
        var futureIntent = await Debts(db, future.Id).SingleAsync(ct);
        futureIntent.CreatedAt.ShouldBe(initialized);
        clock.Advance(TimeSpan.FromMinutes(10) - Epsilon);
        (await w.ScanAsync(absent)).ShouldBe(0);
        clock.Advance(Epsilon);
        (await w.ScanAsync(absent)).ShouldBe(1);
        await CheckTransferAsync(db, future.Row, future.Claim, future.Launch, futureIntent, w.Now, ct);

        var bounded = await w.SeedAsync();
        async Task<int> TimedAttemptAsync(TimeSpan budget, string label)
        {
            var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            w.Client.OnCancelLaunch = token =>
            {
                started.TrySetResult(token);
                return answer.Task.WaitAsync(ct);
            };
            var scan = w.ScanAsync();
            try
            {
                var token = await started.Task.WaitAsync(ct);
                clock.Advance(budget - Epsilon);
                token.IsCancellationRequested.ShouldBeFalse();
                clock.Advance(Epsilon);
                token.IsCancellationRequested.ShouldBeTrue(label);
            }
            finally
            {
                answer.TrySetResult(false);
                await scan;
            }
            return await scan;
        }
        (await TimedAttemptAsync(TimeSpan.FromSeconds(60), "call-limit")).ShouldBe(0);
        (await Debts(db, bounded.Id).SingleAsync(ct)).CreatedAt.ShouldBe(bounded.Intent.CreatedAt);
        clock.SetUtcNow(bounded.Deadline.AddSeconds(-5));
        (await TimedAttemptAsync(TimeSpan.FromSeconds(5), "short-limit")).ShouldBe(1);
        await CheckTransferAsync(db, bounded.Row, bounded.Claim, bounded.Launch, bounded.Intent, w.Now, ct);

        var late = await w.SeedAsync();
        clock.SetUtcNow(late.Deadline - Epsilon);
        w.Client.Cancellations.Clear();
        w.Client.OnCancelLaunch = null;
        w.Client.OnList = _ => { clock.Advance(Epsilon); return Task.CompletedTask; };
        var transferred = await w.ScanAsync();
        w.Client.Cancellations.Count.ShouldBe(0, "late-send");
        transferred.ShouldBe(1);
        w.Client.OnList = null;
        var interrupted = await w.SeedAsync();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        w.Client.OnCancelLaunch = token =>
        {
            stop.Cancel();
            token.ThrowIfCancellationRequested();
            return Task.FromResult(false);
        };
        await Should.ThrowAsync<OperationCanceledException>(w.ScanAsync(token: stop.Token));
        (await Debts(db, interrupted.Id).SingleAsync(ct)).Id.ShouldBe(interrupted.Intent.Id);
    }

    // These cases have already persisted their intent. The first transaction after the
    // untracked selection is settlement. Run the competing writer before taking any locks.
    private sealed class BeforeSettlement(Func<Task> compete) : DbTransactionInterceptor
    {
        public bool Hit { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (Hit) return result;
            Hit = true;
            await compete();
            return result;
        }
    }

    private sealed class CommitFault : Exception;

    private sealed class FenceCommit(Guid id, bool active, Func<Task>? beforeCommit = null) : DbTransactionInterceptor
    {
        public bool Hit { get; private set; }

        public override async ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction,
            TransactionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (Hit) return result;
            // Inspect the actual uncommitted change, including set-based writes.
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """SELECT "Active" FROM "WorkspaceUseReservations" WHERE "Id" = @id""";
            command.Parameters.Add(new NpgsqlParameter("id", id));
            if (await command.ExecuteScalarAsync(cancellationToken) is bool state && state == active)
            {
                Hit = true;
                if (beforeCommit is null) throw new CommitFault();
                await beforeCommit();
            }
            return result;
        }
    }

    [Test, Timeout(35_000)]
    [Arguments("ack")]
    [Arguments("replacement")]
    public async Task C2144_ResumeHandoffRace(string winner, CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider();
        await using var fixture = await SeedFixtureAsync(database.ConnectionString, clock);
        var w = new ResumeWorld(database.ConnectionString, fixture, clock, ct);
        await using var db = w.Open();
        var rows = db.AgentSessions.AsNoTracking();
        var cards = db.Cards.AsNoTracking();
        var reservations = db.WorkspaceUseReservations.AsNoTracking();
        var retired = new SingleRunnerDirectory(w.Client);
        var control = await w.SeedAsync(w.Now.AddMinutes(-11), foreign: true);
        var count = await w.ScanAsync(retired);
        (await rows.SingleAsync(s => s.Id == control.Id, ct)).Status.ShouldBe(SessionStatus.Failed, "control-state");
        count.ShouldBe(1);
        await CheckTransferAsync(db, control.Row, control.Claim, control.Launch, control.Intent, w.Now, ct);
        (await w.ScanAsync(retired)).ShouldBe(0);

        if (winner == "replacement")
        {
            var early = await w.SeedAsync();
            await rows.Where(s => s.Id == early.Id).ExecuteUpdateAsync(u =>
                u.SetProperty(s => s.StartedAt, early.Row.StartedAt + Epsilon), ct);
            await Should.ThrowAsync<ConflictException>(w.CloseAsync(early.Intent));
            clock.SetUtcNow(early.Deadline);
            await w.CloseAsync(early.Intent);
            // The next scenario must hit the selected settlement, not the earlier legacy initializer.
            await rows.Where(s => s.Id == early.Id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running), ct);

            foreach (var change in new[] { "store", "intent", "generation" })
            {
                var selected = await w.SeedAsync(w.Now.AddMinutes(-10));
                var generation = selected.Row.StartedAt;
                var store = selected.Row.RunnerStoreId!.Value;
                var marker = selected.Intent.FailureReason!;
                var next = Launch(selected.Row, selected.Launch!.CanonicalPath, Guid.NewGuid());
                var barrier = new BeforeSettlement(async () =>
                {
                    var session = rows.Where(s => s.Id == selected.Id);
                    if (change == "generation")
                    {
                        generation += Epsilon;
                        await session.ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, generation), ct);
                        db.Add(next);
                        await db.SaveChangesAsync(ct);
                    }
                    else if (change == "store")
                    {
                        store = Guid.NewGuid();
                        await session.ExecuteUpdateAsync(u => u.SetProperty(s => s.RunnerStoreId, store), ct);
                    }
                    else
                    {
                        marker = marker.Replace(store.ToString(), Guid.NewGuid().ToString());
                        await Debts(db, selected.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.FailureReason, marker), ct);
                    }
                });
                var corrections = await w.ScanAsync(retired, barrier);
                barrier.Hit.ShouldBeTrue();
                var after = await rows.SingleAsync(s => s.Id == selected.Id, ct);
                if (change == "intent") corrections.ShouldBe(0, "intent-race");
                after.Status.ShouldBe(SessionStatus.Stopping, change == "generation" ? "successor-state" : "rebound-state");
                after.StartedAt.ShouldBe(generation);
                after.RunnerStoreId.ShouldBe(store);
                corrections.ShouldBe(0);
                (await Debts(db, selected.Id).SingleAsync(ct)).FailureReason.ShouldBe(marker);
                (await reservations.AnyAsync(r => r.Id == selected.Intent.Id, ct)).ShouldBeFalse();
                (await reservations.SingleAsync(r => r.Id == selected.Launch.Id, ct)).Active.ShouldBeTrue();
                if (change == "generation")
                {
                    (await reservations.SingleAsync(r => r.Id == next.Id, ct)).Active.ShouldBeTrue();
                    var closed = await w.CloseAsync(selected.Intent);
                    closed.FailureReason!.ShouldContain("operator");
                    (await Debts(db, selected.Id).AnyAsync(ct)).ShouldBeFalse();
                    (await cards.SingleAsync(c => c.Id == selected.Claim.Id, ct)).OwnerSessionId.ShouldBe(selected.Id, "obsolete-owner");
                    (await w.ScanAsync(retired)).ShouldBe(0);
                    (await Debts(db, selected.Id).AnyAsync(ct)).ShouldBeFalse();
                    (await rows.SingleAsync(s => s.Id == selected.Id, ct)).StartedAt.ShouldBe(generation);
                    (await reservations.SingleAsync(r => r.Id == next.Id, ct)).Active.ShouldBeTrue();

                    var expired = Obligation(selected.Id, "reconciled", selected.Intent.CreatedAt);
                    var capped = Obligation(selected.Id, "reconciled", w.Now.AddSeconds(-1));
                    db.AddRange(expired, capped, Obligation(selected.Id, "reconciled", w.Now));
                    await db.SaveChangesAsync(ct);
                    await new AgentSupervisorStore(db).PruneIncidentsAsync(false, [], w.Now.AddMinutes(-1), 1, ct);
                    (await db.AgentIncidents.AnyAsync(i => i.Id == expired.Id || i.Id == capped.Id, ct)).ShouldBeFalse();
                    var restarted = new ResumeWorld(database.ConnectionString, fixture, clock, ct);
                    (await restarted.ScanAsync(retired)).ShouldBe(0, "pruned-successor");
                    var successor = await rows.SingleAsync(s => s.Id == selected.Id, ct);
                    successor.StartedAt.ShouldBe(generation);
                    successor.Status.ShouldBe(SessionStatus.Stopping);
                    successor.FailureReason.ShouldBe(PendingResume);
                    successor.LastSeenAt.ShouldBe(after.LastSeenAt);
                    (await cards.SingleAsync(c => c.Id == selected.Claim.Id, ct)).OwnerSessionId.ShouldBe(selected.Id);
                    (await Debts(db, selected.Id).AnyAsync(ct)).ShouldBeFalse();
                    (await reservations.Where(r => r.SessionId == selected.Id && r.Active && r.ReleasedAt == null)
                        .Select(r => r.Id).ToListAsync(ct)).ShouldBe([selected.Launch.Id, next.Id], ignoreOrder: true);
                }
                (await cards.SingleAsync(c => c.Id == selected.Claim.Id, ct)).ConcurrencyToken.ShouldBe(selected.Claim.ConcurrencyToken);
            }
            await PhoneHomeResumeDuringPreflightAsync(false, PreflightStop.Rebind, ct, database.ConnectionString);
            await PhoneHomeResumeDuringPreflightAsync(false, PreflightStop.Supersede, ct, database.ConnectionString);
            return;
        }

        w.Client.OnCancelLaunch = _ => Task.FromResult(true);
        foreach (var ackFirst in new[] { true, false })
        {
            var selected = await w.SeedAsync();
            if (!ackFirst)
            {
                await fixture.Runtime.ObserveExitAsync(selected.Id, 0, AgentExitReason.ProcessExited, ct, selected.Row.StartedAt);
                var observed = await rows.SingleAsync(s => s.Id == selected.Id, ct);
                observed.Status.ShouldBe(SessionStatus.Stopping, "exit-pending");
                observed.FailureReason.ShouldBe(PendingResume);
                observed.ExitCode.ShouldBe(0);
                selected.Row.ExitCode = observed.ExitCode;
                (await cards.SingleAsync(c => c.Id == selected.Claim.Id, ct)).OwnerSessionId.ShouldBe(selected.Id);
                (await reservations.SingleAsync(r => r.Id == selected.Launch!.Id, ct)).Active.ShouldBeTrue();
            }
            clock.SetUtcNow(selected.Deadline - Epsilon);
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var ackBarrier = new BeforeSettlement(() =>
            {
                entered.TrySetResult();
                return resume.Task.WaitAsync(ct);
            });
            var ack = w.ScanAsync(barrier: ackBarrier);
            try
            {
                await entered.Task.WaitAsync(ct);
                w.Client.Cancellations.Last().ShouldBe((selected.Id, selected.Row.StartedAt, selected.Row.RunnerStoreId!.Value));
                clock.Advance(Epsilon);
                var expiryBarrier = new BeforeSettlement(async () =>
                {
                    if (!ackFirst) return;
                    resume.TrySetResult();
                    await ack;
                    (await rows.SingleAsync(s => s.Id == selected.Id, ct)).Status.ShouldBe(SessionStatus.Stopped);
                });
                var expiry = await w.ScanAsync(retired, expiryBarrier);
                expiryBarrier.Hit.ShouldBeTrue();
                if (!ackFirst)
                    await CheckTransferAsync(db, selected.Row, selected.Claim, selected.Launch, selected.Intent, w.Now, ct);
                resume.TrySetResult();
                var settled = await ack;
                if (ackFirst)
                {
                    (await reservations.CountAsync(r => r.Id == selected.Intent.Id && r.Active, ct)).ShouldBe(0, "ack-fences");
                    var stopped = await rows.SingleAsync(s => s.Id == selected.Id, ct);
                    stopped.Status.ShouldBe(SessionStatus.Stopped);
                    stopped.TerminationSource.ShouldBe(selected.Row.TerminationSource);
                    stopped.FailureReason.ShouldBeNull();
                    (await cards.SingleAsync(c => c.Id == selected.Claim.Id, ct)).OwnerSessionId.ShouldBeNull();
                    (await Debts(db, selected.Id).AnyAsync(ct)).ShouldBeFalse();
                    (await reservations.SingleAsync(r => r.Id == selected.Launch!.Id, ct)).Active.ShouldBeFalse();
                }
                else
                {
                    (await Debts(db, selected.Id).CountAsync(ct)).ShouldBe(1, "late-proof");
                    await CheckTransferAsync(db, selected.Row, selected.Claim, selected.Launch, selected.Intent, w.Now, ct);
                }
                settled.ShouldBe(ackFirst ? 1 : 0);
                expiry.ShouldBe(ackFirst ? 0 : 1);
                (await w.ScanAsync(retired)).ShouldBe(0);
            }
            finally
            {
                resume.TrySetResult();
                await ack;
            }
        }

        var due = await w.SeedAsync(w.Now.AddMinutes(-10));
        var other = Launch(due.Row, due.Launch!.CanonicalPath, Guid.NewGuid());
        other.SessionId = fixture.SessionId;
        await rows.Where(s => s.Id == fixture.SessionId).ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running), ct);
        var task = Launch(due.Row, other.CanonicalPath, Guid.NewGuid());
        task.TaskId = Guid.NewGuid();
        db.AddRange(other, task);
        await db.SaveChangesAsync(ct);
        var fault = new FenceCommit(due.Intent.Id, true);
        try { await w.ScanAsync(retired, fault); }
        catch (CommitFault) { }
        fault.Hit.ShouldBeTrue();
        (await rows.SingleAsync(s => s.Id == due.Id, ct)).Status.ShouldBe(SessionStatus.Stopping, "transfer-rollback");
        (await cards.SingleAsync(c => c.Id == due.Claim.Id, ct)).OwnerSessionId.ShouldBe(due.Id);
        (await Debts(db, due.Id).SingleAsync(ct)).FailureReason.ShouldBe(due.Intent.FailureReason);
        (await reservations.AnyAsync(r => r.Id == due.Intent.Id, ct)).ShouldBeFalse();
        (await reservations.SingleAsync(r => r.Id == due.Launch.Id, ct)).Active.ShouldBeTrue();
        var busy = false;
        var probe = new FenceCommit(due.Intent.Id, true, async () =>
        {
            await using var scope = fixture.Services.CreateAsyncScope();
            var admission = scope.ServiceProvider.GetRequiredService<WorkspaceUseAdmission>();
            try
            {
                await admission.RequireConsumerAsync(new(WorkspaceReservationKey.For(fixture.Workspace, null, null),
                    WorkspaceReservationKind.Launch, SessionId: Guid.NewGuid()), ct, WorkspaceAdmissionWaitPolicy.Immediate);
            }
            catch (WorkspaceAdmissionBusyException) { busy = true; }
        });
        (await w.ScanAsync(retired, probe)).ShouldBe(1);
        probe.Hit.ShouldBeTrue();
        busy.ShouldBeTrue("exchange-lock");
        (await reservations.SingleAsync(r => r.Id == other.Id, ct)).Active.ShouldBeTrue("other-launch");
        (await reservations.SingleAsync(r => r.Id == task.Id, ct)).Active.ShouldBeTrue();
        await CheckTransferAsync(db, due.Row, due.Claim, due.Launch, due.Intent, w.Now, ct);
    }

    private sealed class DispatchHook : IWorkspaceHookRunner
    {
        public List<string> Paths { get; } = [];

        public Task<WorkspaceHookResult?> RunAsync(WorkspaceHookContext context, string hookName,
            Antiphon.Server.Domain.ValueObjects.WorkspaceHookDefinition? hook, CancellationToken ct)
        {
            if (hook is null) return Task.FromResult<WorkspaceHookResult?>(null);
            Paths.Add(context.WorkspacePath);
            // Stop the permitted dispatch here, before it needs a process.
            return Task.FromResult<WorkspaceHookResult?>(new(hookName, hook.Command, 1, false, "", "", TimeSpan.Zero));
        }

        public Task<WorkspaceHookResult> RunAsync(WorkspaceHookContext context, string hookName, string command,
            TimeSpan timeout, CancellationToken ct) => throw new NotSupportedException();
    }

    [Test, Timeout(35_000)]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2144_RepairDispatchAfterExpiry(bool existing, CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider();
        var hooks = new DispatchHook();
        var manager = new StubWorktreeManager();
        await using var fixture = await LaunchFixture.CreateAsync(new FakeAgentProtocolAdapter(), _ => { }, services =>
        {
            AddAdmission(services);
            services.AddSingleton<IWorkspaceHookRunner>(hooks);
            services.AddSingleton<IWorktreeManager>(manager);
        }, database.ConnectionString, clock);
        var w = new ResumeWorld(database.ConnectionString, fixture, clock, ct);
        var subject = await w.SeedAsync(useCwd: true);
        await using var db = w.Open();
        var card = await db.Cards.Include(c => c.Board).ThenInclude(b => b.Project)
            .SingleAsync(c => c.Id == subject.Claim.Id, ct);
        card.BoardColumnId = await db.BoardColumns.Where(c => c.BoardId == card.BoardId && c.IsActive && !c.IsTerminal)
            .Select(c => c.Id).FirstAsync(ct);
        var repo = card.Board.Project.LocalRepositoryPath!;
        var path = existing ? fixture.Workspace : Path.Combine(repo, $"card-{card.Identifier}");
        if (existing)
        {
            var tree = new Worktree
            {
                Id = Guid.NewGuid(), CardId = card.Id, RepoPath = repo, Path = path, Branch = "feat/current",
                BaseRef = "main", CreatedAt = w.Now, LastTouchedAt = w.Now,
            };
            db.Add(tree);
            await db.SaveChangesAsync(ct);
            card.CurrentWorktreeId = tree.Id;
        }
        else
        {
            await db.WorkspaceUseReservations.Where(r => r.Id == subject.Launch!.Id).ExecuteUpdateAsync(u =>
                u.SetProperty(r => r.CanonicalPath, path).SetProperty(r => r.CommonDirectory, path), ct);
        }
        var workflow = new BoardWorkflowDefinition
        {
            Id = Guid.NewGuid(), BoardId = card.BoardId, Version = 2144, Name = "Dispatch", IsActive = true,
            CreatedAt = w.Now, UpdatedAt = w.Now, Content = "hooks:\n  before_run: witness",
        };
        db.Add(workflow);
        var prior = new RetrySchedule
        {
            Id = Guid.NewGuid(), CardId = card.Id, AttemptCount = 1, LastError = "earlier launch failure",
            LastAttemptAt = w.Now, NextRetryAt = w.Now.AddSeconds(10),
        };
        if (existing) db.Add(prior);
        await db.SaveChangesAsync(ct);
        clock.SetUtcNow(subject.Deadline);
        (await w.ScanAsync()).ShouldBe(1);
        (await db.WorkspaceUseReservations.SingleAsync(r => r.Id == subject.Intent.Id && r.Active, ct))
            .CanonicalPath.ShouldBe(path);

        async Task<string?> DispatchAsync()
        {
            await using var scope = fixture.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var candidate = (await services.GetRequiredService<IOrchestratorStore>().ReadEligibleCandidatesAsync(w.Now,
                [SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping], ct)).SingleOrDefault(c => c.CardId == card.Id);
            candidate.ShouldNotBeNull("recovery custody must not exhaust automatic dispatch");
            var id = await services.GetRequiredService<OrchestratorService>().TryClaimCardAsync(
                card.Id, candidate.ConcurrencyToken, "fake", AgentKind.Raw, 120, 30, w.Now, ct);
            id.ShouldNotBeNull();
            var queue = services.GetRequiredService<AgentSessionLaunchQueue>();
            queue.Enqueue(new(card.Id, "fake", AgentKind.Raw, "dispatch", PreclaimedSessionId: id,
                    BoardWorkflowDefinitionId: workflow.Id),
                new("fake", AgentKind.Raw, "fake", [], new Dictionary<string, string>(), repo, 120, 30));
            await queue.WaitForIdleAsync(TimeSpan.FromSeconds(10), ct);
            return (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id, ct)).FailureReason;
        }

        var schedules = db.RetrySchedules.AsNoTracking().Where(r => r.CardId == card.Id);
        for (var poll = 0; poll < 3; poll++)
        {
            var rejection = await DispatchAsync();
            hooks.Paths.Count.ShouldBe(0, "fenced-hook");
            manager.Writes.ShouldBeEmpty();
            rejection.ShouldBe("workspace_reserved");
            clock.Advance(TimeSpan.FromSeconds(30));
        }
        var held = await schedules.SingleOrDefaultAsync(ct);
        if (existing)
        {
            held.ShouldNotBeNull();
            held.Id.ShouldBe(prior.Id);
            held.AttemptCount.ShouldBe(prior.AttemptCount, "held-retries");
            held.LastError.ShouldBe(prior.LastError);
            held.LastAttemptAt.ShouldBe(prior.LastAttemptAt);
            held.NextRetryAt.ShouldBe(prior.NextRetryAt);
        }
        else
            held.ShouldBeNull("held-retries");
        await w.CloseAsync(subject.Intent);
        (await DispatchAsync()).ShouldNotBeNull().ShouldContain("before_run");
        hooks.Paths.Single().ShouldBe(path);
        manager.Writes.Single().ShouldBe(path);
        var failed = await schedules.SingleAsync(ct);
        failed.AttemptCount.ShouldBe(existing ? 2 : 1);
        failed.LastError.ShouldNotBeNull().ShouldContain("before_run");
    }

    private sealed class StartingWrites : SaveChangesInterceptor
    {
        public int Count { get; private set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Count += eventData.Context!.ChangeTracker.Entries<AgentSession>()
                .Count(e => e.State == EntityState.Modified && e.Entity.Status == SessionStatus.Starting);
            return ValueTask.FromResult(result);
        }
    }

    [Test, Timeout(35_000)]
    public async Task C2144_ResumeOperatorCustody(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider();
        var host = await ResumeHostAsync(database.ConnectionString, clock);
        await using var link = await ResumeConnection.OpenAsync(host, ct);
        var writes = new StartingWrites();
        await using var fixture = await SeedFixtureAsync(database.ConnectionString, clock, host.Directory, writes);
        var w = new ResumeWorld(database.ConnectionString, fixture, clock, ct) { Runner = host.AllowedRunnerId };
        await using var db = w.Open();
        var pending = await w.SeedAsync(useCwd: true);
        var intent = pending.Intent;
        var id = pending.Id;
        var reservations = db.WorkspaceUseReservations.AsNoTracking();
        var token = OperatorTokenFile.ReadOrCreate(host.OperatorTokenPath);
        const string page = "/api/session-runners/slots/release-intents";
        var path = $"{page}/{intent.Id:D}";
        var proof = new RunnerSlotIntentCloseRequest("operator",
            $"Verified {pending.Row.RunnerStoreId:D} generation {pending.Row.StartedAt.Ticks} isolated, no process or launch, ref 2144.");
        async Task<HttpStatusCode> CloseAsync()
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path + "/close") { Content = JsonContent.Create(proof) };
            request.Headers.TryAddWithoutValidation(OperatorTokenFile.Header, token);
            using var response = await host.Http.SendAsync(request, ct);
            return response.StatusCode;
        }
        async Task<T> ReadAsync<T>(string url)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation(OperatorTokenFile.Header, token);
            using var response = await host.Http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<T>(ct))!;
        }
        async Task<IReadOnlyList<RunnerSlotIntentHistoryDto>> ListAsync(Guid session) =>
            (await ReadAsync<RunnerSlotPendingIntentsPageDto>($"{page}?runnerId={w.Runner}&sessionId={session:D}")).Intents;
        async Task CheckDebtAsync(bool recovery)
        {
            var marker = (recovery ? RecoveryPrefix : RetryPrefix) + Identity(pending.Row, pending.Launch!.Id);
            var directory = new SingleRunnerDirectory(w.Client);
            (await RunnerSlotService.ReconcilePendingReleasesAsync(directory, new RunnerSlotStore(db),
                new EfUnitOfWork(db), ct, clock)).ShouldBeEmpty();
            directory.Resolved.Count.ShouldBe(0, "generic-resolve");
            var item = (await ListAsync(id)).Single();
            item.IntentId.ShouldBe(intent.Id);
            item.FailureReason.ShouldBe(marker);
            (await ListAsync(Guid.NewGuid())).ShouldBeEmpty();
            var warnings = await WarningsAsync(db, id, w.Client, clock, ct);
            warnings.Count.ShouldBe(1, recovery ? "recovery-alert" : "retry-alert");
            var warning = warnings.Single();
            warning.ConditionKey.ShouldBe($"session-stop-stuck:{id:N}");
            warning.Evidence.ShouldContain(intent.Id.ToString());
            warning.Evidence.ShouldContain(pending.Row.RunnerStoreId.ToString()!);
            warning.Evidence.ShouldContain(pending.Row.StartedAt.Ticks.ToString());
            warning.Evidence.ShouldContain(pending.Deadline.ToString("O"));
            warning.Evidence.ShouldContain(recovery ? "verify" : "retry");
        }

        (await CloseAsync()).ShouldBe(HttpStatusCode.Conflict, "early-close");
        clock.Advance(TimeSpan.FromMinutes(6));
        await CheckDebtAsync(false);
        var lost = Obligation(id, "pending:" + w.Runner, intent.CreatedAt.AddMinutes(-1));
        db.Add(lost);
        await db.SaveChangesAsync(ct);
        var job = new RunnerSlotReconcileJob(w.Directory, new RunnerSlotStore(db), new EfUnitOfWork(db),
            NullLogger<RunnerSlotReconcileJob>.Instance, clock: clock);
        (await job.ExecuteAsync(ct)).ShouldBe(1);
        (await db.AgentIncidents.AsNoTracking().SingleAsync(i => i.Id == lost.Id, ct)).FailureReason.ShouldBe("reconciled");
        var audited = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id, ct);
        audited.Status.ShouldBe(SessionStatus.Stopping, "ordinary-audit");
        audited.FailureReason.ShouldBe(PendingResume);
        audited.LastSeenAt.ShouldBe(pending.Row.LastSeenAt);
        (await Debts(db, id).SingleAsync(ct)).Id.ShouldBe(intent.Id);
        clock.SetUtcNow(pending.Deadline);
        (await w.ScanAsync(new SingleRunnerDirectory(w.Client))).ShouldBe(1);
        await CheckDebtAsync(true);
        var failure = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id, ct);
        var releasedClaim = await db.Cards.AsNoTracking().SingleAsync(c => c.Id == pending.Claim.Id, ct);
        var retention = new DataRetentionStore(db, new EfUnitOfWork(db));
        (await retention.ReadSessionCandidatesAsync(w.Now.AddDays(1), [], ct)).ShouldNotContain(id, "retention-open");
        fixture.Runtime.IsLiveOrUnknown(id, w.Runner).ShouldBeFalse();
        Directory.Exists(failure.Cwd).ShouldBeTrue();
        await using (var scope = fixture.Services.CreateAsyncScope())
        {
            var service = scope.ServiceProvider.GetRequiredService<AgentSessionService>();
            var spec = new AgentLaunchSpec("claude", AgentKind.ClaudeCode, "claude", [],
                new Dictionary<string, string>(), failure.Cwd, 120, 30);
            await Should.ThrowAsync<ConflictException>(service.ResumeAsync(id, spec, AgentSessionResumeMode.New, ct));
        }
        writes.Count.ShouldBe(0, "resume-write");
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id, ct)).StartedAt.ShouldBe(failure.StartedAt);

        var older = Obligation(id, "pending:elsewhere", intent.CreatedAt.AddMinutes(-1));
        db.Add(older);
        await db.SaveChangesAsync(ct);
        var oldest = (await WarningsAsync(db, id, w.Client, clock, ct)).Single();
        oldest.Evidence.ShouldContain(older.Id.ToString());
        oldest.Evidence.ShouldContain($"{page}?sessionId={id:D}");
        await w.CloseAsync(older);
        var expired = Obligation(id, "reconciled", intent.CreatedAt);
        var capped = Obligation(id, "reconciled", w.Now.AddSeconds(-1));
        db.AddRange(expired, capped, Obligation(id, "reconciled", w.Now));
        await db.SaveChangesAsync(ct);
        await new AgentSupervisorStore(db).PruneIncidentsAsync(false, [], w.Now.AddMinutes(-1), 1, ct);
        (await db.AgentIncidents.AnyAsync(i => i.Id == expired.Id || i.Id == capped.Id, ct)).ShouldBeFalse();
        (await Debts(db, id).SingleAsync(ct)).Id.ShouldBe(intent.Id);

        var launch = pending.Launch!;
        var admission = fixture.Services.GetRequiredService<WorkspaceUseAdmission>();
        var journal = fixture.Services.GetRequiredService<IWorkspaceReservationJournal>();
        await admission.ReleaseAsync(new(launch.Id, launch.Generation, launch.Kind, null, id, null, true), ct);
        await admission.ReleaseSessionConsumersAsync(id, ct);
        clock.Advance(TimeSpan.FromMinutes(16));
        await journal.ReleaseOrphanedConsumersAsync(ct);
        var key = WorkspaceReservationKey.For(launch.CanonicalPath, "b", null);
        var command = new WorkspaceReservationCommand(key, WorkspaceReservationKind.Launch, SessionId: Guid.NewGuid());
        var overlap = await journal.TryAdmitConsumerAsync(command, ct);
        overlap.Reason.ShouldBe("workspace_reserved", "cross-ref");
        (await journal.TryClaimRetirementAsync(new(key, WorkspaceReservationKind.Retirement, Guid.NewGuid(),
            RetirementId: Guid.NewGuid()), ct)).Reason.ShouldBe("workspace_in_use");
        (await journal.TryAdmitConsumerAsync(command with
            { Key = WorkspaceReservationKey.For(fixture.Workspace + "-free", "b", null) }, ct)).Accepted.ShouldBeTrue();
        await CheckTransferAsync(db, pending.Row, pending.Claim, launch, intent, pending.Deadline, ct);

        var pair = Guid.NewGuid();
        var exact = Obligation(pair, RecoveryPrefix + Identity(pending.Row), w.Now);
        var sibling = Obligation(pair, exact.FailureReason!.Replace(w.Runner, w.Runner + "-other"), w.Now);
        db.AddRange(exact, sibling);
        await db.SaveChangesAsync(ct);
        var filtered = await ListAsync(pair);
        filtered.Count.ShouldBe(1, "runner-page");
        filtered.Single().IntentId.ShouldBe(exact.Id);

        WorkspaceUseReservation Fence(Guid fenceId, Guid? task = null) => new()
        {
            Id = fenceId, Kind = WorkspaceReservationKind.HistoricalFence, TaskId = task, CreatedAt = w.Now,
            CanonicalPath = fixture.Workspace + "-" + fenceId, CommonDirectory = fixture.Workspace + "-" + fenceId,
        };
        var independent = Fence(Guid.NewGuid());
        var owned = Fence(Guid.NewGuid(), Guid.NewGuid());
        db.AddRange(independent, owned);
        await db.SaveChangesAsync(ct);
        foreach (var defect in new[] { "absent", "owned", "stale" })
        {
            // Recovery keeps the original cancellation clock. Each case must reach
            // the conditional write, not stop at the automatic-retry deadline.
            var test = Obligation(Guid.NewGuid(), exact.FailureReason!, intent.CreatedAt);
            db.Add(test);
            if (defect != "absent") db.Add(Fence(test.Id, defect == "owned" ? Guid.NewGuid() : null));
            await db.SaveChangesAsync(ct);
            var marker = test.FailureReason!;
            var barrier = new BeforeSettlement(async () =>
            {
                if (defect != "stale") return;
                marker = marker.Replace(pending.Row.RunnerStoreId.ToString()!, Guid.NewGuid().ToString());
                await db.AgentIncidents.Where(i => i.Id == test.Id)
                    .ExecuteUpdateAsync(u => u.SetProperty(i => i.FailureReason, marker), ct);
            });
            var closed = 0;
            try { await w.CloseAsync(test, barrier); closed++; }
            catch (ConflictException) { }
            barrier.Hit.ShouldBeTrue(defect);
            closed.ShouldBe(0, defect == "stale" ? "stale-close" : "absent-fence");
            (await db.AgentIncidents.AsNoTracking().SingleAsync(i => i.Id == test.Id, ct)).FailureReason.ShouldBe(marker);
            if (defect != "absent") (await reservations.SingleAsync(r => r.Id == test.Id, ct)).Active.ShouldBeTrue();
        }
        var fault = new FenceCommit(intent.Id, false);
        await Should.ThrowAsync<CommitFault>(w.CloseAsync(intent, fault));
        fault.Hit.ShouldBeTrue();
        (await Debts(db, id).CountAsync(ct)).ShouldBe(1, "close-rollback");
        (await reservations.SingleAsync(r => r.Id == intent.Id, ct)).Active.ShouldBeTrue();

        var sends = link.Peer.Incoming.Count;
        (await CloseAsync()).ShouldBe(HttpStatusCode.OK);
        (await CloseAsync()).ShouldBe(HttpStatusCode.Conflict);
        var history = await ReadAsync<RunnerSlotIntentHistoryDto>(path);
        history.CreatedAt.ShouldBe(intent.CreatedAt);
        history.FailureReason!.ShouldStartWith("closed:");
        history.FailureReason.ShouldContain(Identity(pending.Row, launch.Id));
        history.FailureReason.ShouldContain(proof.Evidence!);
        history.FailureReason.ShouldContain(proof.Requester!);
        history.FailureReason.ShouldContain(clock.GetUtcNow().ToString("O"));
        var fence = await reservations.SingleAsync(r => r.Id == intent.Id, ct);
        fence.Active.ShouldBeFalse();
        fence.ReleasedAt.ShouldBe(w.Now);
        foreach (var other in new[] { independent, owned })
            (await reservations.SingleAsync(r => r.Id == other.Id, ct)).Active.ShouldBeTrue("other-fence");
        (await ListAsync(id)).ShouldBeEmpty();
        (await WarningsAsync(db, id, w.Client, clock, ct)).ShouldBeEmpty();
        (await retention.ReadSessionCandidatesAsync(w.Now.AddDays(1), [], ct)).ShouldContain(id);
        (await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == id, ct)).FailureReason.ShouldBe(failure.FailureReason);
        (await db.Cards.AsNoTracking().SingleAsync(c => c.Id == releasedClaim.Id, ct)).ConcurrencyToken.ShouldBe(releasedClaim.ConcurrencyToken);
        (await db.AgentTasks.AnyAsync(ct)).ShouldBeFalse();
        (await journal.TryAdmitConsumerAsync(command, ct)).Accepted.ShouldBeTrue();
        link.Peer.Incoming.Count.ShouldBe(sends);
    }

    [Test, Timeout(35_000)]
    public async Task C2144_RepairMirrorRetention(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var clock = new FakeTimeProvider();
        var host = await ResumeHostAsync(database.ConnectionString, clock);
        await using var link = await ResumeConnection.OpenAsync(host, ct, new RunnerCapabilitiesDto(
            "InboxConhost", "inbox", "test", false, Features: [RunnerCapabilityFeatures.WorkspaceRetentionV1],
            VerificationCustodyBackend: null));
        await using var fixture = await SeedFixtureAsync(database.ConnectionString, clock);
        var w = new ResumeWorld(database.ConnectionString, fixture, clock, ct) { Runner = host.AllowedRunnerId };
        var subject = await w.SeedAsync();
        clock.SetUtcNow(subject.Deadline);
        (await w.ScanAsync()).ShouldBe(1);
        await using var db = w.Open();
        await CheckTransferAsync(db, subject.Row, subject.Claim, subject.Launch, subject.Intent, w.Now, ct);
        Guid Mirror(int hours, Guid? bound = null)
        {
            var id = Guid.NewGuid();
            db.Add(new AgentTask
            {
                Id = id, RootTaskId = id, Status = AgentTaskStatus.Succeeded, AgentSessionId = bound,
                RunnerId = w.Runner, Workspace = WorkspaceMode.Worktree, WorktreeBranch = "feat/test",
                RemoteWorktreePath = C1677RetentionServerTests.World.PathOf(id), Result = "done",
                CreatedAt = w.Now.AddDays(-2), CompletedAt = w.Now.AddHours(-hours),
            });
            return id;
        }
        var control = Mirror(26);
        var direct = Mirror(25, subject.Id);
        var late = Mirror(24);
        await db.SaveChangesAsync(ct);
        var monitor = new C1677RetentionServerTests.Monitor(new RunnerWorktreeRetentionSettings
            { Runners = [w.Runner], PauseBetweenSeconds = 0 });
        var ticks = new RunnerWorktreeRetentionTicks(fixture.Services.GetRequiredService<IServiceScopeFactory>(),
            monitor, NullLogger<RunnerWorktreeRetentionTicks>.Instance);
        async Task<RunnerWorktreeRetentionService.TickResult> PreviewAsync()
        {
            await using var scope = w.Open();
            var service = new RunnerWorktreeRetentionService(new RunnerWorktreeRetentionStore(scope), new EfUnitOfWork(scope),
                host.Directory, monitor, clock, NullLogger<RunnerWorktreeRetentionService>.Instance, ticks);
            return (await service.RunPreviewAsync(w.Runner, ct)).Single();
        }
        var sent = new List<Guid>();
        link.Peer.ReplyAsync = async frame =>
        {
            if (frame.Operation == PhoneHomeOperation.WorkspaceRetentionInventory)
                return C1677RetentionServerTests.World.Answer(frame, new PhoneHomeWorkspaceRetentionInventoryResponse([], false));
            if (frame.Operation != PhoneHomeOperation.WorkspaceRetain) return null;
            var request = frame.Payload!.Value.Deserialize<PhoneHomeWorkspaceRetainRequest>(PhoneHomeFraming.Json)!;
            if (request.TaskId == control && sent.Count == 0)
            {
                // Initial classification has ended. Only the final recheck can see this association.
                await using var writer = w.Open();
                writer.Add(new AgentTaskEvent { Id = Guid.NewGuid(), AgentTaskId = late, AgentSessionId = subject.Id,
                    Type = AgentTaskEventType.Dispatched, At = w.Now });
                await writer.SaveChangesAsync(ct);
            }
            sent.Add(request.TaskId);
            return C1677RetentionServerTests.World.Answer(frame, new PhoneHomeWorkspaceRetainResponse(WorkspaceRetentionCodes.WouldRemove));
        };
        var tick = await PreviewAsync();
        tick.Examined.ShouldBe(3);
        sent.First().ShouldBe(control);
        (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == late && e.AgentSessionId == subject.Id, ct)).ShouldBeTrue();
        sent.ShouldBe([control], "mirror-custody");
        tick.Eligible.ShouldBe(2);
        var retention = new RunnerWorktreeRetentionStore(db);
        async Task<bool> EligibleAsync(Guid id) => await retention.IsEvidenceOwnerAsync(w.Runner, w.Now.AddHours(-12), id, ct);
        (await EligibleAsync(direct)).ShouldBeFalse();
        (await EligibleAsync(late)).ShouldBeFalse();
        // Neither an incomplete incident nor a missing reservation grants authority.
        var marker = (await Debts(db, subject.Id).SingleAsync(ct)).FailureReason;
        var incidents = db.AgentIncidents.Where(i => i.Id == subject.Intent.Id);
        var fences = db.WorkspaceUseReservations.Where(r => r.Id == subject.Intent.Id);
        await incidents.ExecuteUpdateAsync(u => u.SetProperty(i => i.FailureReason, "reconciled"), ct);
        (await PreviewAsync()).Eligible.ShouldBe(1, "mirror-fence");
        await incidents.ExecuteUpdateAsync(u => u.SetProperty(i => i.FailureReason, marker), ct);
        await fences.ExecuteUpdateAsync(u => u.SetProperty(r => r.Active, false), ct);
        (await PreviewAsync()).Eligible.ShouldBe(1, "mirror-debt");
        await fences.ExecuteUpdateAsync(u => u.SetProperty(r => r.Active, true), ct);
        (await PreviewAsync()).Eligible.ShouldBe(1);
        await w.CloseAsync(subject.Intent);
        (await EligibleAsync(direct)).ShouldBeTrue();
        (await EligibleAsync(late)).ShouldBeTrue();
        (await PreviewAsync()).Eligible.ShouldBe(3);
        sent.ShouldContain(direct);
        sent.ShouldContain(late);
    }

    [Test, Timeout(35_000)]
    public async Task C2144_ResumeTerminalTask(CancellationToken ct)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(database.ConnectionString));
        var clock = new FakeTimeProvider();
        var now = clock.GetUtcNow().UtcDateTime;
        var store = new WorkspaceSlotReleaseStore(db);
        var release = new WorkspaceSlotReleaseService(store, new EfUnitOfWork(db), null!, clock,
            NullLogger<WorkspaceSlotReleaseService>.Instance);
        async Task<(TerminalSlotRelease Lease, AgentIncident Intent)> SeedAsync(bool recovery)
        {
            var id = Guid.NewGuid();
            var session = new AgentSession
            {
                Id = Guid.NewGuid(), Status = SessionStatus.Failed, RunnerId = "original", RunnerStoreId = Guid.NewGuid(),
                RunnerCwd = "/work", StartedAt = now.AddHours(-1), CreatedAt = now.AddHours(-1), LastSeenAt = now, EndedAt = now,
            };
            var task = new AgentTask
            {
                Id = id, RootTaskId = id, AgentSessionId = session.Id, Status = AgentTaskStatus.Failed,
                RunnerId = session.RunnerId, Attempt = 2, WorktreeBranch = "feat/test", RemoteWorktreePath = "/work/" + id,
                RemoteWorkspaceSlotId = recovery ? "ws-02" : "ws-03", RemoteWorkspaceSlotGeneration = 3,
                CreatedAt = session.CreatedAt, CompletedAt = now,
            };
            var binding = new TaskWorktreeMirrorBinding
            {
                Id = Guid.NewGuid(), TaskId = id, Attempt = task.Attempt, RunnerId = session.RunnerId,
                RunnerStoreId = session.RunnerStoreId.Value.ToString(), PreparationId = Guid.NewGuid(), BindingId = Guid.NewGuid(),
                WorktreePath = task.RemoteWorktreePath, SourceFullRef = "refs/heads/" + task.WorktreeBranch, CreatedAt = now,
            };
            var marker = (recovery ? RecoveryPrefix : RetryPrefix) +
                $"{session.RunnerId}:{session.RunnerStoreId:D}/{session.StartedAt.Ticks}/{Guid.NewGuid():D}/none";
            var intent = Obligation(session.Id, marker, now.AddMinutes(recovery ? -11 : -1));
            db.AddRange(session, task, binding, intent);
            if (recovery)
                db.Add(new WorkspaceUseReservation
                {
                    Id = intent.Id, Kind = WorkspaceReservationKind.HistoricalFence, CanonicalPath = task.RemoteWorktreePath,
                    CommonDirectory = task.RemoteWorktreePath, CreatedAt = now,
                });
            await db.SaveChangesAsync(ct);
            var lease = new TerminalSlotRelease(session.RunnerId, session.RunnerStoreId.Value, task.RemoteWorkspaceSlotId,
                3, id, 2, task.ConcurrencyToken, binding.PreparationId, task.WorktreeBranch, task.RemoteWorktreePath);
            return (lease, intent);
        }

        async Task CheckAsync(TerminalSlotRelease lease, bool eligible, bool held)
        {
            db.ChangeTracker.Clear();
            var task = (await store.ListOwedAsync(ct)).Single(t => t.Id == lease.TaskId);
            var history = (await store.ReadHistoryAsync(task, ct)).ShouldNotBeNull();
            history.PreparationId.ShouldBe(lease.PreparationId);
            history.RunnerStoreId.ShouldBe(lease.RunnerStoreId.ToString());
            history.Stuck.ShouldBeFalse();
            history.Refusals.ShouldBe(0);
            (await release.EligibleAsync(task, ct)).ShouldBe(eligible, "lease-eligible");
            (await store.SessionHoldsSeatAsync(task.AgentSessionId!.Value, ct)).ShouldBe(held);
            var decision = await release.CheckTerminalAsync(new(lease, 1, Guid.NewGuid()), ct);
            decision.Permitted.ShouldBe(eligible);
            if (!eligible) decision.Reason.ShouldBe(WorkspaceSlotReleaseService.TaskLiveCode);
            task.ConcurrencyToken.ShouldBe(lease.Revision);
            task.RemoteWorktreePath.ShouldBe(lease.Path);
            task.RemoteWorkspaceSlotReleasedAt.ShouldBeNull();
        }

        var (lease, recovery) = await SeedAsync(true);
        await CheckAsync(lease, false, true);
        var retry = await SeedAsync(false);
        await CheckAsync(retry.Lease, false, true);
        await RunnerSlotService.CloseIntentAsync(new RunnerSlotStore(db), recovery.Id, "operator",
            "Original host permanently isolated and all processes stopped, case 2144", clock, ct);
        var tasks = db.AgentTasks.Where(t => t.Id == lease.TaskId);
        foreach (var status in new[] { AgentTaskStatus.Failed, AgentTaskStatus.Succeeded, AgentTaskStatus.Canceled,
            AgentTaskStatus.Working, AgentTaskStatus.Failed })
        {
            await tasks.ExecuteUpdateAsync(u => u.SetProperty(t => t.Status, status), ct);
            await CheckAsync(lease, status != AgentTaskStatus.Working, false);
        }
        var sessions = db.AgentSessions.Where(s => s.Id == recovery.SessionId);
        await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running), ct);
        await CheckAsync(lease, false, true);
        await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Failed), ct);
        var kill = Obligation(recovery.SessionId!.Value, $"pending:kill-generation:original:{now.Ticks}", now);
        db.Add(kill);
        await db.SaveChangesAsync(ct);
        await CheckAsync(lease, false, true);
        await db.AgentIncidents.Where(i => i.Id == kill.Id).ExecuteUpdateAsync(u => u.SetProperty(i => i.FailureReason, "reconciled"), ct);
        var debt = new AgentTaskSyncDebt
        {
            Id = Guid.NewGuid(), TaskId = lease.TaskId, Attempt = lease.Attempt, SettlementEventId = Guid.NewGuid(),
            State = AgentTaskSyncDebtState.Pending, CreatedAt = now, UpdatedAt = now,
        };
        db.Add(debt);
        await db.SaveChangesAsync(ct);
        await CheckAsync(lease, false, false);
        await db.AgentTaskSyncDebts.Where(d => d.Id == debt.Id).ExecuteUpdateAsync(u => u
            .SetProperty(d => d.State, AgentTaskSyncDebtState.Held).SetProperty(d => d.ReasonCode, "settlement_sync_episode_changed"), ct);
        await CheckAsync(lease, true, false);
        var child = Guid.NewGuid();
        db.Add(new AgentTask
        {
            Id = child, RootTaskId = lease.TaskId, FollowUpOfTaskId = lease.TaskId,
            Status = AgentTaskStatus.Queued, CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        await CheckAsync(lease, false, false);
        (await db.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == lease.TaskId, ct)).ShouldBeFalse();
    }

    private sealed class HeldResumeProviderProbe : IProviderAuthProbe
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RunnerProviderAuthDto> ProbeAsync(string provider, CancellationToken ct)
        {
            Entered.TrySetResult();
            await Release.Task.WaitAsync(ct);
            return new(provider, true, null, null, DateTimeOffset.UtcNow, null);
        }
    }

    private sealed class ResumePreflightRunner : IPhoneHomeRuntimeSurface
    {
        public int StartCalls { get; private set; }
        private RunnerSessionDto? _session;
        public int OwnedSessionCount => _session is null ? 0 : 1;
        public RunnerCapabilitiesDto Capabilities() => new("InboxConhost", "inbox", "test", false);
        public string Health() => "Healthy";
        public IReadOnlyList<RunnerSessionDto> List() => _session is { } session ? [session] : [];
        public Task<RunnerSessionDto> GetAsync(Guid id, CancellationToken ct) =>
            Task.FromResult(List().Single(s => s.SessionId == id));

        public Task<RunnerSessionDto> StartAsync(RunnerLaunchRequest request, CancellationToken ct)
        {
            StartCalls++;
            _session = new(request.SessionId, 1, DateTime.UtcNow, "Running", null, "", 0,
                AcceptedStartedAt: request.AcceptedStartedAt);
            return Task.FromResult(_session);
        }

        public Task<RunnerKillGenerationResult> KillGenerationAsync(Guid id, DateTime expected, CancellationToken ct) =>
            Task.FromResult(new RunnerKillGenerationResult(id, false, KillGenerationOutcomes.Missing));
        public Task<RunnerSessionDto> ReleaseSlotAsync(Guid id, string reason, CancellationToken ct)
        {
            if (_session is not null) throw new InvalidOperationException("Expected release before launch admission.");
            return Task.FromResult(new RunnerSessionDto(id, null, DateTime.UtcNow, "Exited", null, "Released", 0));
        }
        public RunnerBufferDto GetBuffer(Guid id) => throw new NotSupportedException();
        public Task<RunnerSnapshotDto> GetSnapshotAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public RunnerTranscriptDto GetTranscript(Guid id) => throw new NotSupportedException();
        public Task SendInputAsync(Guid id, string input, CancellationToken ct) => throw new NotSupportedException();
        public Task<RunnerConditionalInputResult> SendConditionalInputAsync(Guid id, RunnerConditionalInputRequest request, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task ClearLiveBufferAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task ResizeAsync(Guid id, int cols, int rows, CancellationToken ct) => throw new NotSupportedException();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task DirectResumeLosesRunningPublicationAfterAdapterStarts(bool replaced)
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var write = new ResumePublicationProbe();
        var adapter = new FakeAgentProtocolAdapter
        {
            StartupOutput = "starting",
            ReadyHold = new(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        adapter.OnTextDelta += _ => started.TrySetResult();
        await using var fixture = await LaunchFixture.CreateAsync(adapter, db => db.AddInterceptors(write), services =>
        {
            services.AddScoped<IWorkspaceReservationJournal, WorkspaceReservationJournal>();
            services.AddScoped<WorkspaceUseAdmission>();
            services.AddScoped<IWorkspaceUseAdmissionStore, WorkspaceUseAdmissionStore>();
        }, database.ConnectionString);
        var cardId = await fixture.PrepareDirectResumeAsync();
        await using var db = fixture.CreateObserverContext();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var operation = fixture.ResumeDirectAsync(ct);
        try
        {
            await started.Task.WaitAsync(ct);
            var sessions = db.AgentSessions.Where(s => s.Id == fixture.SessionId);
            var before = await sessions.AsNoTracking().SingleAsync(ct);
            before.Status.ShouldBe(SessionStatus.Starting);
            adapter.StartedAcceptedGeneration.ShouldBe(before.StartedAt);
            var reservations = db.WorkspaceUseReservations.AsNoTracking().Where(r => r.SessionId == fixture.SessionId);
            var original = await reservations.SingleAsync(ct);
            original.Active.ShouldBeTrue();
            var winnerGeneration = replaced ? before.StartedAt.AddMinutes(1) : before.StartedAt;
            var winnerStatus = replaced ? SessionStatus.Starting : SessionStatus.Stopped;
            await sessions.ExecuteUpdateAsync(u => u
                .SetProperty(s => s.StartedAt, winnerGeneration)
                .SetProperty(s => s.Status, winnerStatus), ct);
            WorkspaceReservationSnapshot? winnerReservation = null;
            if (replaced)
            {
                var admitted = await fixture.Services.GetRequiredService<IWorkspaceReservationJournal>()
                    .TryAdmitConsumerAsync(new WorkspaceReservationCommand(
                        WorkspaceReservationKey.For(fixture.Workspace, "", fixture.Workspace),
                        WorkspaceReservationKind.Launch, null, fixture.SessionId), ct);
                admitted.Accepted.ShouldBeTrue();
                winnerReservation = admitted.Snapshot;
                winnerReservation.ShouldNotBeNull();
            }

            write.Armed = true;
            adapter.ReadyHold.SetResult(true);
            (await Should.ThrowAsync<ConflictException>(operation.WaitAsync(ct))).Code
                .ShouldBe("session_resume_superseded");
            var winner = await sessions.AsNoTracking().SingleAsync(ct);
            winner.StartedAt.ShouldBe(winnerGeneration);
            winner.Status.ShouldBe(winnerStatus);
            adapter.KillGenerationCalls.ShouldBe([before.StartedAt]);
            adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
            (await reservations.SingleAsync(r => r.Id == original.Id, ct)).Active.ShouldBeFalse();
            if (winnerReservation is not null)
                (await reservations.SingleAsync(r => r.Id == winnerReservation.Id, ct)).Active.ShouldBeTrue();
            (await db.Cards.AsNoTracking().SingleAsync(c => c.Id == cardId, ct)).OwnerSessionId
                .ShouldBe(replaced ? fixture.SessionId : (Guid?)null);
            write.AffectedRows.ShouldBe([0]);
        }
        finally
        {
            guard.Cancel();
            adapter.ReadyHold.TrySetResult(true);
            await Task.WhenAny(operation);
        }
    }

    private sealed class ResumePublicationProbe : DbCommandInterceptor
    {
        public bool Armed { get; set; }
        public List<int> AffectedRows { get; } = [];

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken ct = default)
        {
            if (Armed && command.CommandText.StartsWith("UPDATE \"AgentSessions\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"Status\"", StringComparison.Ordinal))
                AffectedRows.Add(result);
            return ValueTask.FromResult(result);
        }
    }

    [Test]
    public async Task TerminalCardReconciliationDoesNotKillAReopenedSession()
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var race = new ClaimedCardReadRace();
        var replacement = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(replacement, db => db.AddInterceptors(race),
            _ => { }, database.ConnectionString);
        var cardId = await fixture.PrepareDirectResumeAsync();
        await using var db = fixture.CreateObserverContext();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var cards = db.Cards.Where(c => c.Id == cardId);
        var card = await cards.AsNoTracking().SingleAsync(ct);
        var terminalColumn = await db.BoardColumns.FirstAsync(c => c.BoardId == card.BoardId && c.IsTerminal, ct);
        var sessions = db.AgentSessions.Where(s => s.Id == fixture.SessionId);
        await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Running), ct);
        await cards.ExecuteUpdateAsync(u => u
            .SetProperty(c => c.BoardColumnId, terminalColumn.Id)
            .SetProperty(c => c.Status, CardStatus.Done)
            .SetProperty(c => c.OwnerSessionId, fixture.SessionId), ct);

        replacement.RegisterOnStart = fixture.Runtime;
        await using var sweep = fixture.Services.CreateAsyncScope();
        race.Sweep = sweep.ServiceProvider.GetRequiredService<AppDbContext>();
        race.ReplaceAsync = async token =>
        {
            // Complete the old generation and reopen before the stale sweep can stop it.
            await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.Status, SessionStatus.Stopped), token);
            await cards.ExecuteUpdateAsync(u => u
                .SetProperty(c => c.BoardColumnId, card.BoardColumnId)
                .SetProperty(c => c.Status, card.Status)
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.ConcurrencyToken, Guid.NewGuid()), token);
            await using var resume = fixture.Services.CreateAsyncScope();
            await resume.ServiceProvider.GetRequiredService<AgentSessionService>().ResumeAsync(fixture.SessionId,
                new("fake", AgentKind.ClaudeCode, "fake", [], new Dictionary<string, string>(), fixture.Workspace, 120, 30), AgentSessionResumeMode.New, token);
        };

        var orchestrator = sweep.ServiceProvider.GetRequiredService<OrchestratorService>();
        orchestrator.Pause();
        int? reconciled = null;
        try { reconciled = (await orchestrator.PollTickAsync(ct)).Reconciled; }
        catch (DbUpdateConcurrencyException) { /* Assert the runner effect before the stale card write. */ }
        race.ReplaceAsync.ShouldBeNull("the card was reopened and resumed after the sweep read it");
        replacement.Started.ShouldBeTrue();
        replacement.Killed.ShouldBeFalse("a terminal stop cannot act on a replacement generation");
        replacement.Disposed.ShouldBeFalse();
        reconciled.ShouldBe(0);
        var current = await sessions.AsNoTracking().SingleAsync(ct);
        current.Status.ShouldBe(SessionStatus.Running);
        current.StartedAt.ShouldBe(replacement.StartedAcceptedGeneration!.Value);
        var reopened = await cards.AsNoTracking().SingleAsync(ct);
        reopened.BoardColumnId.ShouldBe(card.BoardColumnId);
        reopened.OwnerSessionId.ShouldBe(fixture.SessionId);
    }

    private sealed class ClaimedCardReadRace : DbCommandInterceptor
    {
        public AppDbContext? Sweep { get; set; }
        public Func<CancellationToken, Task>? ReplaceAsync { get; set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            if (ReferenceEquals(eventData.Context, Sweep) && ReplaceAsync is { } replace
                && command.CommandText.Contains("FROM \"Cards\"", StringComparison.Ordinal)
                && command.CommandText.Contains("\"OwnerSessionId\" IS NOT NULL", StringComparison.Ordinal))
            {
                ReplaceAsync = null;
                await replace(ct);
            }
            return result;
        }
    }

    [Test]
    public async Task CardReconciliationCannotFailAReplacementAtItsMissingRuntimeWrite()
    {
        await using var database = await TestDbFixture.CreateIsolatedSchemaAsync();
        var race = new CardReconciliationWriteRace();
        await using var fixture = await LaunchFixture.CreateAsync(new FakeAgentProtocolAdapter(),
            db => db.AddInterceptors(race), _ => { }, database.ConnectionString);
        var cardId = await fixture.PrepareDirectResumeAsync();
        await using var db = fixture.CreateObserverContext();
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = guard.Token;
        var sessions = db.AgentSessions.Where(s => s.Id == fixture.SessionId);
        var expired = DateTime.UtcNow.AddMinutes(-10);
        var replacement = SessionGeneration.Next(expired, DateTime.UtcNow);
        await sessions.ExecuteUpdateAsync(u => u
            .SetProperty(s => s.Status, SessionStatus.Starting)
            .SetProperty(s => s.StartedAt, expired)
            .SetProperty(s => s.LastSeenAt, expired), ct);
        var cards = db.Cards.Where(c => c.Id == cardId);
        await cards.ExecuteUpdateAsync(u => u.SetProperty(c => c.OwnerSessionId, fixture.SessionId), ct);
        race.ReplaceAsync = async token =>
        {
            (await sessions.ExecuteUpdateAsync(u => u
                .SetProperty(s => s.Status, SessionStatus.Running)
                .SetProperty(s => s.StartedAt, replacement)
                .SetProperty(s => s.LastSeenAt, replacement), token)).ShouldBe(1);
        };

        await using var scope = fixture.Services.CreateAsyncScope();
        var orchestrator = scope.ServiceProvider.GetRequiredService<OrchestratorService>();
        orchestrator.Pause();
        (await orchestrator.PollTickAsync(ct)).Reconciled.ShouldBe(0);
        race.ReplaceAsync.ShouldBeNull("the replacement won after the absence probe, immediately before the write");
        var winner = await sessions.AsNoTracking().SingleAsync(ct);
        winner.StartedAt.ShouldBe(replacement);
        winner.Status.ShouldBe(SessionStatus.Running);
        (await cards.AsNoTracking().SingleAsync(ct)).OwnerSessionId.ShouldBe(fixture.SessionId);
        (await db.RetrySchedules.AnyAsync(r => r.CardId == cardId, ct)).ShouldBeFalse();
    }

    private sealed class CardReconciliationWriteRace : DbCommandInterceptor
    {
        public Func<CancellationToken, Task>? ReplaceAsync { get; set; }

        private async Task ReplaceBeforeWriteAsync(DbCommand command, CancellationToken ct)
        {
            if (ReplaceAsync is not { } replace
                || !command.CommandText.Contains("UPDATE \"AgentSessions\"", StringComparison.Ordinal))
                return;
            ReplaceAsync = null;
            await replace(ct);
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
        {
            await ReplaceBeforeWriteAsync(command, ct);
            return result;
        }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            await ReplaceBeforeWriteAsync(command, ct);
            return result;
        }
    }

    [Test]
    public async Task Card_launch_failure_outside_the_timeout_branches_kills_before_disposing()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            PromptFailure = _ => new PromptDeliveryException("No composer evidence for the work prompt."),
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var card = await fixture.CreateCardAsync();

        var start = fixture.StartCardSessionAsync(card, "do the work");

        await Should.ThrowAsync<PromptDeliveryException>(start);
        adapter.Lifecycle.ShouldBe(["Kill", "Dispose"]);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.CardId == card);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        var attempt = await db.RunAttempts.SingleAsync(a => a.CardId == card);
        attempt.Phase.ShouldBe(RunPhase.Failed);
    }

    /// <summary>
    /// Missing native history ends the one resume attempt and leaves an explicit durable decision.
    /// </summary>
    [Test]
    public async Task Resume_not_found_kills_the_process_and_holds_without_fallback()
    {
        // The needle Claude prints when the conversation it was asked to resume is gone.
        var resumeAdapter = new FakeAgentProtocolAdapter
        {
            StartupOutput = "No conversation found with session ID: 0b5f2f7e",
            ReadyResult = false,
        };
        var freshAdapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(resumeAdapter, freshAdapter);
        freshAdapter.RegisterOnStart = fixture.Runtime;

        await using (var seed = LaunchFixture.CreateContext())
            await seed.AgentSessions.Where(s => s.Id == fixture.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.HerdrSupervisionFailureKind, HerdrSupervisionFailureKind.PaneClosed));

        await Should.ThrowAsync<ResumeTargetMissingException>(fixture.LaunchInteractiveAsync(resume: true));
        resumeAdapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
        freshAdapter.Started.ShouldBeFalse();
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.RestartFailureKind.ShouldBe(RestartFailureKind.ContinuityUnavailable);
        session.InteractiveLaunchCompletedAt.ShouldBeNull();
        (await db.AgentSupervisionStates.SingleAsync(s => s.AgentId == fixture.AgentId)).ContinuityReason
            .ShouldBe(StandingContinuityReason.NativeSessionMissing);
    }

    /// <summary>GitHub #74: the runner's 409 herdr_claude_native_session_missing is a missing resume target, never a create.</summary>
    [Test]
    public async Task Claude_runner_native_session_missing_holds_without_create()
    {
        var resumeAdapter = new FakeAgentProtocolAdapter
        {
            ThrowOnStart = new ConflictException("Cannot resume: native history is missing.", HerdrProblemTypes.ClaudeNativeSessionMissing),
        };
        var freshAdapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(resumeAdapter, freshAdapter);
        freshAdapter.RegisterOnStart = fixture.Runtime;

        var missing = await Should.ThrowAsync<ResumeTargetMissingException>(fixture.LaunchInteractiveAsync(resume: true));
        missing.Message.ShouldContain("native history is missing");
        freshAdapter.Started.ShouldBeFalse();
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.RestartFailureKind.ShouldBe(RestartFailureKind.ContinuityUnavailable);
    }

    /// <summary>GitHub #74: a resumed Herdr Claude conversation never shows the first-launch ready screen; no wait, no kill.</summary>
    [Test]
    public async Task Herdr_Claude_resume_does_not_wait_for_the_first_launch_ready_screen()
    {
        var resumeAdapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(resumeAdapter, new FakeAgentProtocolAdapter());
        await using (var seed = LaunchFixture.CreateContext())
            await seed.AgentSessions.Where(s => s.Id == fixture.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.SessionBackend, SessionBackend.Herdr));

        await fixture.LaunchInteractiveAsync(resume: true);

        resumeAdapter.Lifecycle.ShouldNotContain("KillGeneration");
        resumeAdapter.ReadyWaits.ShouldBe(0);
        resumeAdapter.ResumedReadyWaits.ShouldBe(0);
        await using var db = LaunchFixture.CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId)).Status.ShouldBe(SessionStatus.Running);
    }

    /// <summary>
    /// GitHub #187: a resumed Herdr Grok conversation never shows the first-launch ready screen either. It is checked
    /// with the resumed-conversation probe instead of that screen: the seat stays Running and its pane is not killed.
    /// When the resumed conversation never appears, the probe fails and the launch still fails and kills.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Gh187_Herdr_Grok_resume_checks_the_resumed_conversation_not_the_first_launch_screen(bool resumedReady)
    {
        var resumeAdapter = new FakeAgentProtocolAdapter { ReadyResult = false, ResumedReadyResult = resumedReady };
        await using var fixture = await LaunchFixture.CreateAsync(resumeAdapter, new FakeAgentProtocolAdapter());
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);
        await SetSessionBackendAsync(fixture.SessionId, SessionBackend.Herdr);
        var grokHome = Directory.CreateTempSubdirectory("antiphon-gh187-grok-home-").FullName;
        try
        {
            var launch = fixture.LaunchInteractiveAsync(resume: true, spec: GrokSpec(fixture.Workspace, grokHome));
            if (resumedReady)
                await launch;
            else
                await Should.ThrowAsync<InvalidOperationException>(launch);

            resumeAdapter.ReadyWaits.ShouldBe(0, "the first-launch screen is never waited for on a Herdr Grok resume");
            resumeAdapter.ResumedReadyWaits.ShouldBe(1);
            await using var db = LaunchFixture.CreateContext();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            if (resumedReady)
            {
                resumeAdapter.Lifecycle.ShouldNotContain("KillGeneration");
                session.Status.ShouldBe(SessionStatus.Running);
            }
            else
            {
                resumeAdapter.Lifecycle.ShouldContain("KillGeneration");
                session.Status.ShouldBe(SessionStatus.Failed);
            }
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// GitHub #74 (CARD-2198), #187: the first-launch ready wait is left out only for a Herdr RESUME. A pty-host
    /// resume and a Herdr fresh launch that never show the ready screen still fail and kill, for Claude and Grok.
    /// </summary>
    [Test]
    [Arguments(SessionBackend.PtyHost, AgentKind.ClaudeCode, true)]
    [Arguments(SessionBackend.Herdr, AgentKind.ClaudeCode, false)]
    [Arguments(SessionBackend.PtyHost, AgentKind.Grok, true)]
    [Arguments(SessionBackend.Herdr, AgentKind.Grok, false)]
    public async Task Gh74_ready_false_still_fails_outside_a_Herdr_resume(SessionBackend backend, AgentKind kind, bool resume)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await using (var seed = LaunchFixture.CreateContext())
            await seed.AgentSessions.Where(s => s.Id == fixture.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.SessionBackend, backend)
                .SetProperty(s => s.AgentKind, kind));
        var grokHome = Directory.CreateTempSubdirectory("antiphon-gh74-grok-home-").FullName;
        try
        {
            var spec = kind == AgentKind.Grok ? GrokSpec(fixture.Workspace, grokHome) : null;
            await Should.ThrowAsync<InvalidOperationException>(fixture.LaunchInteractiveAsync(resume: resume, spec: spec));
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }

        adapter.Lifecycle.ShouldContain("KillGeneration");
        adapter.ReadyWaits.ShouldBe(1);
        adapter.ResumedReadyWaits.ShouldBe(0);
        await using var db = LaunchFixture.CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId)).Status.ShouldBe(SessionStatus.Failed);
    }

    /// <summary>
    /// GitHub #74 (CARD-2198): an automated-input custody refusal after Running keeps the pane only for Herdr Claude.
    /// The same refusal on a pty-host Claude or a Herdr Grok session still fails and kills. The refusal is raised by
    /// the SessionStarted publication, the first step after the row is Running.
    /// </summary>
    [Test]
    [Arguments(SessionBackend.PtyHost, AgentKind.ClaudeCode, false)]
    [Arguments(SessionBackend.Herdr, AgentKind.Grok, false)]
    [Arguments(SessionBackend.Herdr, AgentKind.ClaudeCode, true)]
    public async Task Gh74_custody_refusal_after_Running_keeps_only_a_Herdr_Claude_pane(SessionBackend backend, AgentKind kind, bool kept)
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter,
            extraServices: s => s.AddSingleton<IEventBus>(new RefusingSessionStartedEventBus()));
        await using (var seed = LaunchFixture.CreateContext())
            await seed.AgentSessions.Where(s => s.Id == fixture.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.SessionBackend, backend)
                .SetProperty(s => s.AgentKind, kind));

        if (kept)
            await fixture.LaunchInteractiveAsync();
        else
            await Should.ThrowAsync<ProviderDialogInputRefusedException>(fixture.LaunchInteractiveAsync());

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        if (kept)
        {
            adapter.Lifecycle.ShouldNotContain("KillGeneration");
            session.Status.ShouldBe(SessionStatus.Running);
            // CARD-2198 item 4: the kept pane is a completed interactive launch, so the supervisor healthy-uptime
            // backoff reset can fire for the seat.
            session.InteractiveLaunchCompletedAt.ShouldNotBeNull();
        }
        else
        {
            adapter.Lifecycle.ShouldContain("KillGeneration");
            session.Status.ShouldBe(SessionStatus.Failed);
            session.InteractiveLaunchCompletedAt.ShouldBeNull();
        }
    }

    private sealed class RefusingSessionStartedEventBus : IEventBus
    {
        public Task PublishToGroupAsync(string group, string eventName, object payload, CancellationToken ct = default) =>
            eventName == "SessionStarted"
                ? Task.FromException(new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ModalBlocked))
                : Task.CompletedTask;

        public Task PublishToAllAsync(string eventName, object payload, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Test]
    public async Task Missing_resume_does_not_launch_a_second_process_or_invent_its_Herdr_timeout()
    {
        var resume = new FakeAgentProtocolAdapter { StartupOutput = "No conversation found with session ID: 0b5f2f7e", ReadyResult = false };
        var fresh = new FakeAgentProtocolAdapter { ThrowOnStart = HerdrSupervisionBackoffTests.Timeout() };
        await using var fixture = await LaunchFixture.CreateAsync(resume, fresh);
        await Should.ThrowAsync<ResumeTargetMissingException>(fixture.LaunchInteractiveAsync(resume: true));
        fresh.Started.ShouldBeFalse();
        await using var db = LaunchFixture.CreateContext();
        var row = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        row.Status.ShouldBe(SessionStatus.Failed);
        row.HerdrSupervisionFailureKind.ShouldBeNull();
        row.RestartFailureKind.ShouldBe(RestartFailureKind.ContinuityUnavailable);
    }

    /// <summary>
    /// Standing Grok passes strict resume to the runner even when the server sees no native directory.
    /// </summary>
    [Test]
    public async Task Standing_Grok_missing_local_directory_keeps_resume_for_the_authoritative_runner()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);

        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(grokHome);
        try
        {
            await fixture.LaunchInteractiveAsync(
                resume: true,
                spec: GrokSpec(fixture.Workspace, grokHome));

            adapter.Started.ShouldBeTrue();
            adapter.StartedArgs.ShouldContain("--resume");
            adapter.StartedArgs.ShouldContain(fixture.SessionId.ToString("D"));
            adapter.StartedArgs.ShouldNotContain("--session-id");
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// CARD-0383: runner 409 <c>herdr_grok_native_session_missing</c> on a Resume launch is the
    /// same continuity decision as Claude's missing conversation. Never create using the same id.
    /// </summary>
    [Test]
    public async Task Grok_runner_native_session_missing_holds_without_create()
    {
        var resumeAdapter = new FakeAgentProtocolAdapter
        {
            ThrowOnStart = new ConflictException(
                "refusing to type `--resume` : no grok session directory",
                HerdrProblemTypes.GrokNativeSessionMissing),
        };
        var freshAdapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(resumeAdapter, freshAdapter);
        freshAdapter.RegisterOnStart = fixture.Runtime;
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);

        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        var encoded = Uri.EscapeDataString(Path.GetFullPath(fixture.Workspace));
        Directory.CreateDirectory(Path.Combine(grokHome, "sessions", encoded, fixture.SessionId.ToString("D")));
        try
        {
            await Should.ThrowAsync<ResumeTargetMissingException>(() => fixture.LaunchInteractiveAsync(
                resume: true, spec: GrokSpec(fixture.Workspace, grokHome)));
            resumeAdapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
            freshAdapter.Started.ShouldBeFalse();
            await using var db = LaunchFixture.CreateContext();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            session.Status.ShouldBe(SessionStatus.Failed);
            session.RestartFailureKind.ShouldBe(RestartFailureKind.ContinuityUnavailable);
            (await db.AgentSupervisionStates.SingleAsync(s => s.AgentId == fixture.AgentId)).ContinuityReason
                .ShouldBe(StandingContinuityReason.NativeSessionMissing);
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>
    /// CARD-0383: a Grok row whose native directory exists (any cwd encoding) keeps <c>--resume</c>.
    /// </summary>
    [Test]
    public async Task Grok_resume_of_a_row_with_a_native_session_keeps_resume()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);

        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        var encoded = Uri.EscapeDataString(@"D:\src\OTHER-machine\repo");
        Directory.CreateDirectory(Path.Combine(grokHome, "sessions", encoded, fixture.SessionId.ToString("D")));
        try
        {
            await fixture.LaunchInteractiveAsync(
                resume: true,
                spec: GrokSpec(fixture.Workspace, grokHome));

            adapter.Started.ShouldBeTrue();
            adapter.StartedArgs.ShouldContain("--resume");
            adapter.StartedArgs.ShouldContain(fixture.SessionId.ToString("D"));
            adapter.StartedArgs.ShouldNotContain("--session-id");
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task Grok_raw_multiline_rules_in_a_launch_argument_refuses_the_launch_before_the_process_starts()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);
        var sentinel = "card0382-sentinel-" + Guid.NewGuid().ToString("N");
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(grokHome);
        try
        {
            var spec = new AgentLaunchSpec(
                "fake", AgentKind.Grok, "fake",
                ["--always-approve", "--rules", "line one\nline two " + sentinel],
                new Dictionary<string, string> { ["GROK_HOME"] = grokHome },
                fixture.Workspace, 120, 30);

            // CARD-0382 is a Windows argv policy. Off Windows the same payload is delivered
            // verbatim (GrokRulesArgvPolicy returns null) and the process is allowed to start.
            if (OperatingSystem.IsWindows())
            {
                var ex = await Should.ThrowAsync<ConflictException>(
                    () => fixture.LaunchInteractiveAsync(spec: spec));
                ex.Code.ShouldBe(GrokRulesArgvPolicy.ProblemCode);
                adapter.Started.ShouldBeFalse();

                await using var db = LaunchFixture.CreateContext();
                var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
                session.Status.ShouldBe(SessionStatus.Failed);
                session.HerdrSupervisionFailureKind.ShouldBe(HerdrSupervisionFailureKind.NonQualifying);
                session.FailureReason.ShouldNotBeNull();
                session.FailureReason.ShouldContain(GrokRulesArgvPolicy.ProblemCode);
                session.FailureReason.ShouldContain("--rules");
                session.FailureReason.ShouldNotContain(sentinel);
                session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
                session.EndedAt.ShouldNotBeNull();
            }
            else
            {
                await fixture.LaunchInteractiveAsync(spec: spec);
                adapter.Started.ShouldBeTrue();
                adapter.StartedArgs.ShouldContain("line one\nline two " + sentinel);

                await using var db = LaunchFixture.CreateContext();
                var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
                session.Status.ShouldBe(SessionStatus.Running);
                session.HerdrSupervisionFailureKind.ShouldBeNull();
                (session.FailureReason ?? "").ShouldNotContain(sentinel);
                session.FailureReason.ShouldBeNull();
                session.TerminationSource.ShouldBe(SessionTerminationSource.Unknown);
                session.EndedAt.ShouldBeNull();
            }
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task Grok_raw_multiline_rules_in_a_launch_argument_refuses_the_launch_before_the_process_starts_on_resume_too()
    {
        var resumeAdapter = new FakeAgentProtocolAdapter();
        var freshAdapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(resumeAdapter, freshAdapter);
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);
        var sentinel = "card0382-sentinel-" + Guid.NewGuid().ToString("N");
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        var encoded = Uri.EscapeDataString(Path.GetFullPath(fixture.Workspace));
        Directory.CreateDirectory(Path.Combine(grokHome, "sessions", encoded, fixture.SessionId.ToString("D")));
        try
        {
            var spec = new AgentLaunchSpec(
                "fake", AgentKind.Grok, "fake",
                ["--always-approve", "--rules", "line one\nline two " + sentinel],
                new Dictionary<string, string> { ["GROK_HOME"] = grokHome },
                fixture.Workspace, 120, 30);

            if (OperatingSystem.IsWindows())
            {
                var ex = await Should.ThrowAsync<ConflictException>(
                    () => fixture.LaunchInteractiveAsync(resume: true, spec: spec));
                ex.Code.ShouldBe(GrokRulesArgvPolicy.ProblemCode);
                resumeAdapter.Started.ShouldBeFalse();
                freshAdapter.Started.ShouldBeFalse();
            }
            else
            {
                await fixture.LaunchInteractiveAsync(resume: true, spec: spec);
                resumeAdapter.Started.ShouldBeTrue();
                freshAdapter.Started.ShouldBeFalse();
                resumeAdapter.StartedArgs.ShouldContain("line one\nline two " + sentinel);
                resumeAdapter.StartedArgs.ShouldContain("--resume");
            }
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task Grok_herdr_launch_whose_rules_come_from_an_env_token_is_refused_server_side()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);
        await SetSessionBackendAsync(fixture.SessionId, SessionBackend.Herdr);
        var sentinel = "card0382-sentinel-" + Guid.NewGuid().ToString("N");
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(grokHome);
        try
        {
            var spec = new AgentLaunchSpec(
                "fake", AgentKind.Grok, "fake",
                ["--rules", "$env:GROK_RULES"],
                new Dictionary<string, string>
                {
                    ["GROK_HOME"] = grokHome,
                    ["GROK_RULES"] = "a\nb " + sentinel,
                },
                fixture.Workspace, 120, 30,
                Backend: SessionBackend.Herdr);

            if (OperatingSystem.IsWindows())
            {
                var ex = await Should.ThrowAsync<ConflictException>(
                    () => fixture.LaunchInteractiveAsync(spec: spec));
                ex.Code.ShouldBe(GrokRulesArgvPolicy.ProblemCode);
                ex.Message.ShouldContain(GrokRulesArgvPolicy.ReasonLineBreak);
                ex.Message.ShouldContain("GROK_RULES");
                ex.Message.ShouldNotContain(sentinel);
                adapter.Started.ShouldBeFalse();
            }
            else
            {
                // Herdr expands $env:NAME for the scan only. Off Windows that scan allows the
                // line break, and the launched argv stays the token — the secret is not copied in.
                // ShouldNotContain compares whole arguments, so exclusion is an ordinal substring.
                await fixture.LaunchInteractiveAsync(spec: spec);
                adapter.Started.ShouldBeTrue();
                adapter.StartedArgs.ShouldContain("$env:GROK_RULES");
                var secretArgument = adapter.StartedArgs.FirstOrDefault(
                    argument => argument.Contains(sentinel, StringComparison.Ordinal));
                adapter.StartedArgs
                    .Any(argument => argument.Contains(sentinel, StringComparison.Ordinal))
                    .ShouldBeFalse("argv copied the rules secret into an argument: " + secretArgument);
                string.Join('\n', adapter.StartedArgs).ShouldNotContain(GrokRulesArgvPolicy.ProblemCode);
            }
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task Grok_pty_host_launch_with_an_env_token_value_is_not_expanded_and_passes_the_rules_guard()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(grokHome);
        try
        {
            var spec = new AgentLaunchSpec(
                "fake", AgentKind.Grok, "fake",
                ["--rules", "$env:GROK_RULES"],
                new Dictionary<string, string>
                {
                    ["GROK_HOME"] = grokHome,
                    ["GROK_RULES"] = "a\nb card0382-not-expanded",
                },
                fixture.Workspace, 120, 30);

            await fixture.LaunchInteractiveAsync(spec: spec);
            adapter.Started.ShouldBeTrue();
            adapter.StartedArgs.ShouldContain("$env:GROK_RULES");
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    [Test]
    public async Task Grok_rules_equals_form_and_append_system_prompt_alias_are_refused()
    {
        await AssertGrokRawArgsRefused(["--rules=a\nb"]);
        await AssertGrokRawArgsRefused(["--append-system-prompt", "a\r\nb"]);
    }

    /// <summary>
    /// A runner that already reaped the failed process returns false from Kill; disposal still runs.
    /// </summary>
    [Test]
    public async Task Killing_an_already_reaped_missing_resume_is_harmless()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            StartupOutput = "No conversation found with session ID: 0b5f2f7e",
            ReadyResult = false,
            KillResult = false,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await Should.ThrowAsync<ResumeTargetMissingException>(fixture.LaunchInteractiveAsync(resume: true));
        adapter.KillGenerationCalls.ShouldNotBeEmpty();
        adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.RestartFailureKind.ShouldBe(RestartFailureKind.ContinuityUnavailable);
    }

    /// <summary>
    /// CARD-0312 S3 / CARD-0311 item 1. "Agent process did not become ready." was true and useless
    /// on the Antiphon-Orchestrator resume: the first /start failed the 60-second readiness budget,
    /// the second succeeded, and the 168% context that explained both was nowhere in the sentence a
    /// human read. Rung 1 measures a process painting a screen, so when the session's fullness is
    /// known the message names it.
    /// </summary>
    [Test]
    public async Task A_ready_failure_names_the_context_fullness_that_explains_it()
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await fixture.SeedContextUsageAsync(inputTokens: 336_000);

        await Should.ThrowAsync<InvalidOperationException>(fixture.LaunchInteractiveAsync());

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.FailureReason.ShouldNotBeNull();
        session.FailureReason.ShouldStartWith("Agent process did not become ready (resuming a session at ");
        session.FailureReason.ShouldContain("168", customMessage:
            "336 000 tokens against the 200 000 default ceiling is 168% — the whole explanation");
    }

    [Test]
    [Timeout(10_000)]
    public async Task Cancellation_during_readiness_enrichment_preserves_failure(CancellationToken ct)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = new ReadinessFullnessRead(async queryToken =>
        {
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            queryToken.ThrowIfCancellationRequested();
        });
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, db => db.AddInterceptors(lookup));
        var cardId = await fixture.PrepareDirectResumeAsync();
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var resume = fixture.ResumeDirectAsync(caller.Token);
        try
        {
            var first = await Task.WhenAny(entered.Task, resume).WaitAsync(TimeSpan.FromSeconds(5), ct);
            first.ShouldBe(entered.Task, "the readiness failure should reach the optional fullness query");
            caller.Cancel();
            release.SetResult();

            (await Should.ThrowAsync<InvalidOperationException>(resume.WaitAsync(ct))).Message
                .ShouldBe(AgentSessionService.NotReadyBase);

            await using var observer = fixture.CreateObserverContext();
            var session = await observer.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId, ct);
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldBe(AgentSessionService.NotReadyBase);
            adapter.StartedAcceptedGeneration.ShouldBe(session.StartedAt);
            adapter.KillGenerationCalls.ShouldBe([session.StartedAt]);
            adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
            (await observer.Cards.SingleAsync(c => c.Id == cardId, ct)).OwnerSessionId.ShouldBeNull();
            fixture.Services.GetRequiredService<ILaunchOwnership>().Owns(fixture.SessionId).ShouldBeFalse();
        }
        finally
        {
            caller.Cancel();
            release.TrySetResult();
            await Task.WhenAny(resume).WaitAsync(ct);
        }
    }

    // A cold bridge can take longer than the readiness test's entire deadline. Let TUnit
    // prepare this case's stopped session before it starts timing the failed resume.
    public sealed class UnavailableReadinessFixture : TUnit.Core.Interfaces.IAsyncInitializer, IAsyncDisposable
    {
        private readonly ReadinessFullnessRead _lookup = new(_ =>
            Task.FromException(new InvalidOperationException("Fullness query unavailable")));
        private LaunchFixture? _fixture;

        public bool LookupEntered => _lookup.Entered;

        public async Task InitializeAsync()
        {
            var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
            _fixture = await LaunchFixture.CreateAsync(adapter, db => db.AddInterceptors(_lookup));
            await _fixture.PrepareDirectResumeAsync();
        }

        public Task ResumeDirectAsync(CancellationToken ct) => _fixture!.ResumeDirectAsync(ct);

        public ValueTask DisposeAsync() => _fixture?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    [Test]
    [ClassDataSource<UnavailableReadinessFixture>]
    [Timeout(10_000)]
    public async Task Unavailable_readiness_enrichment_preserves_failure(
        UnavailableReadinessFixture fixture, CancellationToken ct)
    {
        (await Should.ThrowAsync<InvalidOperationException>(fixture.ResumeDirectAsync(ct).WaitAsync(ct))).Message
            .ShouldBe(AgentSessionService.NotReadyBase);
        fixture.LookupEntered.ShouldBeTrue();
        ct.IsCancellationRequested.ShouldBeFalse();
    }

    [Test]
    [Timeout(10_000)]
    public async Task Uncooperative_readiness_lookup_does_not_delay_failed_resume_cleanup(CancellationToken ct)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var queryCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lookup = new ReadinessFullnessRead(async queryToken =>
        {
            using var registration = queryToken.Register(() => queryCanceled.TrySetResult());
            entered.SetResult();
            await release.Task.WaitAsync(ct);
            throw new InvalidOperationException("Fullness lookup failed after the deadline");
        });
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, db => db.AddInterceptors(lookup));
        var cardId = await fixture.PrepareDirectResumeAsync();

        var resume = fixture.ResumeDirectAsync(ct);
        try
        {
            var first = await Task.WhenAny(entered.Task, resume).WaitAsync(TimeSpan.FromSeconds(5), ct);
            first.ShouldBe(entered.Task, "the optional lookup must actually start");

            await using var observer = fixture.CreateObserverContext();
            var session = await observer.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId, ct);
            adapter.KillGenerationCalls.ShouldBe([session.StartedAt],
                "cleanup must kill the accepted generation before the optional lookup can finish");
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldBe(AgentSessionService.NotReadyBase);
            (await observer.Cards.SingleAsync(c => c.Id == cardId, ct)).OwnerSessionId.ShouldBeNull();
            fixture.Services.GetRequiredService<ILaunchOwnership>().Owns(fixture.SessionId).ShouldBeFalse();
            lookup.Context.ShouldNotBeSameAs(fixture.Services.GetRequiredService<AppDbContext>());

            (await Should.ThrowAsync<InvalidOperationException>(resume.WaitAsync(TimeSpan.FromSeconds(3), ct)))
                .Message.ShouldBe(AgentSessionService.NotReadyBase);
            await queryCanceled.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
            release.Task.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            release.TrySetResult();
            await Task.WhenAny(resume).WaitAsync(ct);
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task Standing_start_retries_readiness_failure_during_enrichment(CancellationToken ct)
    {
        const string retryPrompt = "Retry the standing launch.\nKeep the complete second line.";
        var launchClock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var lookupBarrier = new PauseBarrier();
        var lookup = new ReadinessFullnessRead(async _ =>
        {
            lookupBarrier.SignalPaused();
            await lookupBarrier.Release.Task.WaitAsync(ct);
        }, afterRead: true);
        var queueLog = new ReadinessQueueLog();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new FakeAgentProtocolAdapter { ReadyResult = false };
        var retry = new FakeAgentProtocolAdapter { ReadyHold = ready };
        await using var fixture = await LaunchFixture.CreateAsync(new QueueAdapterFactory([failed, retry]), services =>
        {
            services.AddSingleton<ILogger<AgentSessionLaunchQueue>>(queueLog);
            services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
            services.AddScoped(sp => ActivatorUtilities.CreateInstance<AgentSessionService>(sp, launchClock));
            services.AddSingleton(Options.Create(new Antiphon.Server.Application.Settings.SessionRunnerSettings
            {
                VerifyExecutablesOnServer = false,
            }));
            services.AddSingleton<IOptionsMonitor<AgentRegistrySettings>>(
                new BridgeQueueHarness.OptionsMonitorStub<AgentRegistrySettings>(new()
                {
                    DefaultDefinition = "fake",
                    Definitions = { ["fake"] = new AgentDefinition { Kind = "ClaudeCode", Exe = "fake" } },
                }));
        }, db => db.AddInterceptors(lookup));
        fixture.WireDelivery(retry);
        await fixture.SeedContextUsageAsync(inputTokens: 336_000);
        // The usage came from a completed turn, so retry has no interrupted work to continue.
        await fixture.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        await using var db = fixture.CreateObserverContext();
        var sessions = db.AgentSessions.Where(s => s.Id == fixture.SessionId);
        await sessions.ExecuteUpdateAsync(u => u.SetProperty(s => s.StandingAgentId, fixture.AgentId), ct);
        await db.Agents.Where(a => a.Id == fixture.AgentId).ExecuteUpdateAsync(u => u
            .SetProperty(a => a.WorkingDirectory, fixture.Workspace)
            .SetProperty(a => a.Kind, AgentKind.ClaudeCode)
            .SetProperty(a => a.AlwaysOn, true), ct);

        var generation = await sessions.Select(s => s.StartedAt).SingleAsync(ct);
        var queue = fixture.Services.GetRequiredService<AgentSessionLaunchQueue>();
        queue.EnqueueInteractiveSession(fixture.SessionId, fixture.AgentId, generation,
            new AgentLaunchSpec("fake", AgentKind.ClaudeCode, "fake", [], new Dictionary<string, string>(),
                fixture.Workspace, 120, 30), remoteControlName: null, initialPrompt: "Original launch prompt.");
        try
        {
            await lookupBarrier.Paused.Task.WaitAsync(ct);
            var control = fixture.Services.GetRequiredService<AgentControlService>();
            await control.StartAsync(fixture.AgentId, new StartAgentRequest(Prompt: retryPrompt), ct);

            var accepted = await sessions.AsNoTracking().SingleAsync(ct);
            accepted.StartedAt.ShouldBeGreaterThan(generation,
                "Start must accept a new generation while the failed launch's optional lookup is held");
            queueLog.Failure.Task.IsCompleted.ShouldBeFalse("the first launch is still inside its optional lookup");
            queue.OwnsGeneration(fixture.SessionId, accepted.StartedAt).ShouldBeTrue();

            lookupBarrier.SignalRelease();
            (await queueLog.Failure.Task.WaitAsync(ct)).Message.ShouldBe(AgentSessionService.NotReadyBase);
            queue.OwnsGeneration(fixture.SessionId, accepted.StartedAt)
                .ShouldBeTrue("the old launch completion must leave the retry's registration in place");
            var afterLookup = await sessions.AsNoTracking().SingleAsync(ct);
            afterLookup.StartedAt.ShouldBe(accepted.StartedAt);
            afterLookup.Status.ShouldBe(SessionStatus.Starting);
            afterLookup.FailureReason.ShouldBeNull();

            ready.SetResult(true);
            await queue.WaitForIdleAsync(TimeSpan.FromSeconds(5), ct);
            retry.StartedSessionId.ShouldBe(fixture.SessionId);
            retry.StartedAcceptedGeneration.ShouldBe(accepted.StartedAt);
            var running = await sessions.AsNoTracking().SingleAsync(ct);
            running.StartedAt.ShouldBe(accepted.StartedAt);
            running.Status.ShouldBe(SessionStatus.Running);
            running.FailureReason.ShouldBeNull();
            var prompts = await db.TranscriptEntries.Where(t => t.AgentSessionId == fixture.SessionId
                && t.Kind == TranscriptKinds.UserPrompt).Select(t => new { t.Text, t.CreatedAt }).ToListAsync(ct);
            prompts.Select(p => p.Text).ShouldBe([retryPrompt]);
            prompts.Single().CreatedAt.ShouldBeGreaterThanOrEqualTo(accepted.StartedAt);
        }
        finally
        {
            lookupBarrier.SignalRelease();
            ready.TrySetResult(true);
            await queue.WaitForIdleAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
    }

    private sealed class ReadinessQueueLog : ILogger<AgentSessionLaunchQueue>
    {
        public TaskCompletionSource<Exception> Failure { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
                Failure.TrySetResult(exception.GetBaseException());
        }
    }

    [Test]
    [Timeout(10_000)]
    public async Task Direct_resume_readiness_failure_survives_its_cleanup_exit_observer(CancellationToken ct)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var cardId = await fixture.PrepareDirectResumeAsync();
        SessionExitDisposition? disposition = null;
        (SessionStatus Status, SessionTerminationSource Source, string? Reason)? exitStamp = null;
        adapter.OnKillGeneration = async () =>
        {
            disposition = await SessionExitObservation.ObserveMatchingAsync(fixture.Runtime,
                fixture.SessionId, 0, AgentExitReason.KilledByRequest, fixture.CreateObserverContext, ct);
            await using var exitObserver = fixture.CreateObserverContext();
            var observed = await exitObserver.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId, ct);
            exitStamp = (observed.Status, observed.TerminationSource, observed.FailureReason);
        };

        (await Should.ThrowAsync<InvalidOperationException>(fixture.ResumeDirectAsync(ct).WaitAsync(ct)))
            .Message.ShouldBe(AgentSessionService.NotReadyBase);

        disposition.ShouldBe(SessionExitDisposition.Applied);
        exitStamp.ShouldBe((SessionStatus.Stopped, SessionTerminationSource.ProcessExit, null));
        await using var observer = fixture.CreateObserverContext();
        var session = await observer.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId, ct);
        session.FailureReason.ShouldBe(AgentSessionService.NotReadyBase);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        adapter.KillGenerationCalls.ShouldBe([session.StartedAt]);
        adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
        (await observer.Cards.SingleAsync(c => c.Id == cardId, ct)).OwnerSessionId.ShouldBeNull();
    }

    [Test]
    [Timeout(10_000)]
    public async Task Cancellation_in_the_ready_wait_remains_cancellation(CancellationToken ct)
    {
        using var canceledWait = new CancellationTokenSource();
        canceledWait.Cancel();
        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ready.SetCanceled(canceledWait.Token);
        var lookup = new ReadinessFullnessRead(_ => Task.CompletedTask);
        var adapter = new FakeAgentProtocolAdapter { ReadyHold = ready };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, db => db.AddInterceptors(lookup));
        var cardId = await fixture.PrepareDirectResumeAsync();

        (await Should.ThrowAsync<OperationCanceledException>(fixture.ResumeDirectAsync(ct).WaitAsync(ct)))
            .CancellationToken.ShouldBe(canceledWait.Token);
        lookup.Entered.ShouldBeFalse();
        await using var observer = fixture.CreateObserverContext();
        var session = await observer.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId, ct);
        session.Status.ShouldBe(SessionStatus.Stopped);
        session.FailureReason.ShouldBeNull();
        adapter.KillGenerationCalls.ShouldBe([session.StartedAt]);
        adapter.Lifecycle.ShouldBe(["KillGeneration", "Dispose"]);
        (await observer.Cards.SingleAsync(c => c.Id == cardId, ct)).OwnerSessionId.ShouldBeNull();
    }

    private sealed class ReadinessFullnessRead(Func<CancellationToken, Task> onRead, bool afterRead = false) : DbCommandInterceptor
    {
        public DbContext? Context { get; private set; }
        public bool Entered => Context is not null;

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (!afterRead && IsFullnessRead(command))
            {
                Context = eventData.Context;
                await onRead(ct);
            }
            return result;
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
            CommandExecutedEventData eventData, DbDataReader result, CancellationToken ct = default)
        {
            // The lookup has already selected the failed generation when the retry commits.
            if (afterRead && IsFullnessRead(command))
            {
                Context = eventData.Context;
                await onRead(ct);
            }
            return result;
        }

        private static bool IsFullnessRead(DbCommand command) =>
            command.CommandText.StartsWith("SELECT a.\"Id\", a.\"EffectiveModelId\", a.\"AgentKind\"", StringComparison.Ordinal)
            && command.CommandText.Contains("FROM \"AgentSessions\"", StringComparison.Ordinal);
    }

    /// <summary>
    /// CARD-1190: a ready-gate kill (exit code 0, KilledByRequest) and the launch-failure write
    /// both lock the session. The launch catch takes the session first, matching
    /// CloseSessionOnExitAsync. The exit observer can commit ProcessExit for that kill before
    /// the catch reloads. That stamp is cleared only when the kill result, generation, and stamp
    /// time all belong to this cleanup, so the not-ready error sticks.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_kill_records_the_not_ready_error_instead_of_ProcessExit(
        CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        var barrier = new ConfirmedLockBarrier { HoldConfirmedSession = true };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, barrier.Configure);
        Task<SessionExitDisposition>? exit = null;
        var sessionLockHeld = false;
        string? sessionLockDetail = null;
        adapter.OnKillGeneration = async () =>
        {
            exit = SessionExitObservation.ObserveMatchingAsync(
                fixture.Runtime, fixture.SessionId, exitCode: 0, AgentExitReason.KilledByRequest,
                LaunchFixture.CreateContext);
            // SessionLockConfirmed is set from ReaderExecutedAsync, after SELECT ... FOR UPDATE
            // has returned. HoldConfirmedSession keeps that transaction open for the probe.
            // A throw here is swallowed by launch cleanup, so the result is asserted below.
            await barrier.SessionLockConfirmed.WaitAsync(TimeSpan.FromSeconds(10));
            try
            {
                sessionLockHeld = await SessionTupleLockHeldAsync(fixture.SessionId);
                if (!sessionLockHeld)
                    sessionLockDetail = await DescribeSessionLocksAsync(fixture.SessionId);
            }
            catch (Exception ex)
            {
                sessionLockDetail = ex.ToString();
            }
            finally
            {
                barrier.ReleaseSessionHold();
            }

            await exit;
        };

        var thrown = await Should.ThrowAsync<Exception>(() => fixture.LaunchInteractiveAsync(ct: cancellationToken));
        var postgres = FindPostgres(thrown);
        postgres.ShouldBeNull();
        thrown.GetBaseException().Message.ShouldContain(AgentSessionService.NotReadyBase);

        exit.ShouldNotBeNull();
        (await exit!).ShouldBe(SessionExitDisposition.Applied);
        barrier.ConfirmedSessionAfterExecute.ShouldBeTrue();
        sessionLockDetail.ShouldBeNull(sessionLockDetail ?? "");
        sessionLockHeld.ShouldBeTrue(
            "the session row lock is confirmed only after SELECT ... FOR UPDATE has returned");

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldBe(AgentSessionService.NotReadyBase);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        var verdict = AgentTaskLiveness.ClassifyFailure(
            fixture.SessionId,
            new AgentTaskLiveness.SessionSnapshot(
                session.Status, session.EndedAt, session.FailureReason,
                session.TerminationSource, session.ExitCode, session.LaunchBlock),
            hasTranscriptEntries: false);
        verdict.FailureCode.ShouldNotBe(AgentTaskFailureCode.StoppedBeforeFirstPrompt);
        verdict.Reason.ShouldContain(AgentSessionService.NotReadyBase);
        verdict.Reason.ShouldNotContain("ProcessExit");
        verdict.Reason.ShouldNotContain("exited on its own");
    }

    /// <summary>
    /// CARD-1190: a ProcessExit whose time predates this cleanup's kill is an earlier crash.
    /// The not-ready failure still throws, and the row keeps that stamp.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_kill_leaves_an_earlier_crash_stamp(CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var crashedAt = DateTime.UtcNow.AddMinutes(-10);
        const string crash = "Process exited (ProcessExited, code 1).";
        await using (var seed = LaunchFixture.CreateContext())
        {
            var row = await seed.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            row.TerminationSource = SessionTerminationSource.ProcessExit;
            row.FailureReason = crash;
            row.ExitCode = 1;
            row.EndedAt = crashedAt;
            await seed.SaveChangesAsync();
        }

        var thrown = await Should.ThrowAsync<Exception>(() => fixture.LaunchInteractiveAsync(ct: cancellationToken));
        thrown.GetBaseException().Message.ShouldContain(AgentSessionService.NotReadyBase);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        session.FailureReason.ShouldBe(crash);
        session.ExitCode.ShouldBe(1);
        session.EndedAt.ShouldNotBeNull();
        session.EndedAt!.Value.ShouldBe(crashedAt, TimeSpan.FromSeconds(1));
        var agent = await db.Agents.SingleAsync(a => a.Id == fixture.AgentId);
        agent.Status.ShouldBe(AgentStatus.Failed);
    }

    /// <summary>
    /// CARD-1190: a kill-shaped ProcessExit stamped in the moment before this cleanup issues
    /// the kill is still an earlier exit. Dropping the issued-at comparison would rewrite it.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_kill_leaves_a_stamp_from_just_before_the_kill(CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            ReadyResult = false,
            ExitReason = AgentExitReason.KilledByRequest,
            ExitCode = 0,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var stampedAt = DateTime.UtcNow.AddMilliseconds(-5);
        await using (var seed = LaunchFixture.CreateContext())
        {
            var row = await seed.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            row.TerminationSource = SessionTerminationSource.ProcessExit;
            row.FailureReason = null;
            row.ExitCode = 0;
            row.EndedAt = stampedAt;
            await seed.SaveChangesAsync();
        }

        var thrown = await Should.ThrowAsync<Exception>(() => fixture.LaunchInteractiveAsync(ct: cancellationToken));
        thrown.GetBaseException().Message.ShouldContain(AgentSessionService.NotReadyBase);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        session.FailureReason.ShouldBeNull();
        session.ExitCode.ShouldBe(0);
        session.EndedAt.ShouldNotBeNull();
        session.EndedAt!.Value.ShouldBe(stampedAt, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// CARD-1190: a natural crash observed while the ready-gate kill is in flight shares the
    /// kill's generation and is stamped at observation time, which is after the kill was issued.
    /// The exit code matches the kill result on purpose: ownership has to reject the
    /// ProcessExited cause, not a code mismatch.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_kill_leaves_an_in_window_natural_crash(CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false, ExitCode = 1 };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        const string crash = "Process exited (ProcessExited, code 1). process ended (exit code 1; signal unknown)";
        adapter.OnKillGeneration = async () =>
        {
            adapter.ExitReason = AgentExitReason.ProcessExited;
            adapter.ExitCode = 1;
            await SessionExitObservation.ObserveMatchingAsync(
                fixture.Runtime, fixture.SessionId, exitCode: 1, AgentExitReason.ProcessExited,
                LaunchFixture.CreateContext);
        };

        var thrown = await Should.ThrowAsync<Exception>(() => fixture.LaunchInteractiveAsync(ct: cancellationToken));
        thrown.GetBaseException().Message.ShouldContain(AgentSessionService.NotReadyBase);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        session.FailureReason.ShouldBe(crash);
        session.ExitCode.ShouldBe(1);
    }

    /// <summary>
    /// CARD-1190: a kill that does not report this generation dead must not clear a ProcessExit
    /// even when the stamp's time is after the kill was issued.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_kill_leaves_a_stamp_the_kill_did_not_produce(CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false, KillResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var stampedAt = DateTime.UtcNow.AddMinutes(30);
        const string crash = "Process exited (ProcessExited, code 7).";
        await using (var seed = LaunchFixture.CreateContext())
        {
            var row = await seed.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            row.TerminationSource = SessionTerminationSource.ProcessExit;
            row.FailureReason = crash;
            row.ExitCode = 7;
            row.EndedAt = stampedAt;
            await seed.SaveChangesAsync();
        }

        var thrown = await Should.ThrowAsync<Exception>(() => fixture.LaunchInteractiveAsync(ct: cancellationToken));
        thrown.GetBaseException().Message.ShouldContain(AgentSessionService.NotReadyBase);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        session.FailureReason.ShouldBe(crash);
        session.ExitCode.ShouldBe(7);
    }

    /// <summary>
    /// CARD-1190: a ProcessExit written for a different generation than the one this cleanup
    /// killed stays on the row.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_kill_leaves_a_stamp_from_another_generation(CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        const string crash = "earlier generation crashed";
        adapter.OnKillGeneration = async () =>
        {
            await using var db = LaunchFixture.CreateContext();
            var row = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            row.StartedAt = SessionGeneration.Next(row.StartedAt, DateTime.UtcNow.AddHours(1));
            row.TerminationSource = SessionTerminationSource.ProcessExit;
            row.FailureReason = crash;
            row.ExitCode = 9;
            row.EndedAt = row.StartedAt.AddMinutes(-5);
            row.Status = SessionStatus.Failed;
            await db.SaveChangesAsync();
        };

        await fixture.LaunchInteractiveAsync(ct: cancellationToken);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        session.FailureReason.ShouldBe(crash);
        session.ExitCode.ShouldBe(9);
        session.Status.ShouldBe(SessionStatus.Failed);
    }

    /// <summary>
    /// CARD-1190: a user stop locks the session and then the agent, the same order as the
    /// launch-failure catch. The barrier confirms each lock only after its statement returns,
    /// then holds the first lock until the other writer has confirmed its first lock. The old
    /// agent-then-session stop deadlocks (40P01). This order does not.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_stop_race_does_not_deadlock(CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false };
        var barrier = new ConfirmedLockBarrier { CrossWait = true };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, barrier.Configure);
        adapter.RegisterOnStart = fixture.Runtime;
        Exception? stopFailure = null;
        Task? stop = null;
        adapter.OnKillGeneration = async () =>
        {
            stop = Task.Run(async () =>
            {
                try
                {
                    await using var scope = fixture.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<AgentControlService>()
                        .StopAsync(fixture.AgentId, CancellationToken.None);
                }
                catch (Exception ex)
                {
                    stopFailure = ex;
                }
            });
            await barrier.FirstLockConfirmed.WaitAsync(TimeSpan.FromSeconds(10));
        };

        var thrown = await Should.ThrowAsync<Exception>(() => fixture.LaunchInteractiveAsync(ct: cancellationToken));
        FindPostgres(thrown).ShouldBeNull();
        stop.ShouldNotBeNull();
        await stop!;
        FindPostgres(stopFailure).ShouldBeNull();
        barrier.ConfirmedSessionAfterExecute.ShouldBeTrue();
        barrier.ConfirmedAgentAfterExecute.ShouldBeTrue();

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBeOneOf(SessionStatus.Failed, SessionStatus.Stopped);
    }

    /// <summary>
    /// CARD-1190: a specialist delete whose session row is Failed but whose runtime is still
    /// live used to hold the agent row while KillAsync wrote the session. Stop holds the
    /// session and then waits for the agent. Start Stop, wait until its session lock has
    /// returned, then delete. The old order deadlocks (40P01).
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_stop_versus_delete_does_not_deadlock(CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter();
        var barrier = new ConfirmedLockBarrier { CrossWait = true };
        // The harness registers AgentSessionService but not IDelegateSessionStopper, so Delete
        // would skip the kill and 409 while the registered adapter is still live. Production
        // wires the same factory (Program.cs).
        await using var fixture = await LaunchFixture.CreateAsync(adapter, barrier.Configure, services =>
            services.AddScoped<IDelegateSessionStopper>(sp => sp.GetRequiredService<AgentSessionService>()));
        fixture.Runtime.Register(fixture.SessionId, adapter);
        await using (var seed = LaunchFixture.CreateContext())
        {
            var agent = await seed.Agents.SingleAsync(a => a.Id == fixture.AgentId);
            agent.StandingSpecialistRole = AgentTaskRole.Check;
            agent.StandingSpecialistOwnerId = agent.Id;
            var session = await seed.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            session.Status = SessionStatus.Failed;
            session.EndedAt = DateTime.UtcNow;
            session.TerminationSource = SessionTerminationSource.ProcessExit;
            session.ExitCode = 1;
            session.FailureReason = "Process exited (ProcessExited, code 1).";
            await seed.SaveChangesAsync();
        }

        Exception? stopFailure = null;
        var stop = Task.Run(async () =>
        {
            try
            {
                await using var scope = fixture.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AgentControlService>()
                    .StopAsync(fixture.AgentId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                stopFailure = ex;
            }
        }, cancellationToken);

        (await Task.WhenAny(barrier.SessionLockConfirmed, Task.Delay(TimeSpan.FromSeconds(15), cancellationToken)))
            .ShouldBe(barrier.SessionLockConfirmed);

        Exception? deleteFailure = null;
        var delete = Task.Run(async () =>
        {
            try
            {
                await using var scope = fixture.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<AgentService>()
                    .DeleteAsync(fixture.AgentId, CancellationToken.None);
            }
            catch (Exception ex)
            {
                deleteFailure = ex;
            }
        }, cancellationToken);

        await Task.WhenAll(stop, delete);
        // KillAsync swallows a 40P01 and Delete then throws agent_delete_session_live. Either
        // that conflict or a postgres exception on Stop is the cycle. A missing agent after a
        // successful delete is a NotFound from Stop's refetch, which is not the cycle.
        if (stopFailure is not null)
            stopFailure.ShouldBeOfType<NotFoundException>(stopFailure.ToString());
        deleteFailure.ShouldBeNull(deleteFailure?.ToString() ?? "");
        FindPostgres(stopFailure).ShouldBeNull();
        FindPostgres(deleteFailure).ShouldBeNull();
        barrier.ConfirmedSessionAfterExecute.ShouldBeTrue();
        barrier.ConfirmedAgentAfterExecute.ShouldBeTrue();
        adapter.Killed.ShouldBeTrue();

        await using var db = LaunchFixture.CreateContext();
        (await db.Agents.AnyAsync(a => a.Id == fixture.AgentId)).ShouldBeFalse();
    }

    /// <summary>
    /// CARD-1190: after the specialist delete commits its locks, Start can resume the same
    /// session id onto a new generation before the kill. The kill must not hit that generation,
    /// and the delete aborts instead of removing the agent.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_delete_does_not_kill_a_generation_started_in_the_unlocked_gap(
        CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter, services =>
            services.AddScoped<IDelegateSessionStopper>(sp => sp.GetRequiredService<AgentSessionService>()));
        fixture.Runtime.Register(fixture.SessionId, adapter);
        DateTime originalGeneration;
        await using (var seed = LaunchFixture.CreateContext())
        {
            var agent = await seed.Agents.SingleAsync(a => a.Id == fixture.AgentId);
            agent.StandingSpecialistRole = AgentTaskRole.Check;
            agent.StandingSpecialistOwnerId = agent.Id;
            var session = await seed.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            session.Status = SessionStatus.Failed;
            session.EndedAt = DateTime.UtcNow;
            session.TerminationSource = SessionTerminationSource.ProcessExit;
            session.ExitCode = 1;
            session.FailureReason = "Process exited (ProcessExited, code 1).";
            originalGeneration = session.StartedAt;
            await seed.SaveChangesAsync();
        }

        await using var scope = fixture.Services.GetRequiredService<IServiceScopeFactory>().CreateAsyncScope();
        var agents = scope.ServiceProvider.GetRequiredService<AgentService>();
        var resumedGeneration = SessionGeneration.Next(originalGeneration, DateTime.UtcNow.AddMinutes(5));
        agents.SpecialistDeleteBeforeUnlockedKill = async ct =>
        {
            await using var db = LaunchFixture.CreateContext();
            var row = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId, ct);
            row.StartedAt = resumedGeneration;
            row.Status = SessionStatus.Starting;
            row.TerminationSource = SessionTerminationSource.Unknown;
            row.EndedAt = null;
            row.ExitCode = null;
            row.FailureReason = null;
            await db.SaveChangesAsync(ct);
            adapter.StartedAcceptedGeneration = resumedGeneration;
        };

        var conflict = await Should.ThrowAsync<ConflictException>(() =>
            agents.DeleteAsync(fixture.AgentId, cancellationToken));
        conflict.Code.ShouldBe("specialist_delete_generation_changed");
        adapter.Killed.ShouldBeFalse();
        adapter.KillCount.ShouldBe(0);
        adapter.Lifecycle.ShouldBeEmpty();

        await using var verify = LaunchFixture.CreateContext();
        (await verify.Agents.AnyAsync(a => a.Id == fixture.AgentId)).ShouldBeTrue();
        var kept = await verify.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        SessionGeneration.Equal(kept.StartedAt, resumedGeneration).ShouldBeTrue();
        kept.Status.ShouldBe(SessionStatus.Starting);
        kept.TerminationSource.ShouldBe(SessionTerminationSource.Unknown);
    }

    /// <summary>
    /// CARD-1190: a natural exit code 0 can be stamped before the adapter watcher reports a
    /// cause. The kill's boolean and an Unknown reason must not rewrite that stamp into
    /// "Agent process did not become ready."
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task A_ready_gate_kill_leaves_a_natural_zero_exit_when_the_watcher_is_late(
        CancellationToken cancellationToken)
    {
        var adapter = new FakeAgentProtocolAdapter { ReadyResult = false, DelayExitWatcher = true };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        SessionExitDisposition? observed = null;
        adapter.OnKillGeneration = async () =>
        {
            observed = await SessionExitObservation.ObserveMatchingAsync(
                fixture.Runtime, fixture.SessionId, exitCode: 0, AgentExitReason.ProcessExited,
                LaunchFixture.CreateContext);
        };

        var thrown = await Should.ThrowAsync<Exception>(() => fixture.LaunchInteractiveAsync(ct: cancellationToken));
        thrown.GetBaseException().Message.ShouldContain(AgentSessionService.NotReadyBase);
        observed.ShouldBe(SessionExitDisposition.Applied);
        adapter.ExitReason.ShouldBe(AgentExitReason.Unknown);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        session.FailureReason.ShouldBeNull();
        session.ExitCode.ShouldBe(0);
        session.Status.ShouldBe(SessionStatus.Stopped);
    }

    /// <summary>
    /// True when another transaction already holds this session row. A granted
    /// <c>SELECT … FOR UPDATE</c> is recorded on the tuple header; pg_locks lists that lock
    /// only while someone is waiting for it, so a global tuple-lock count cannot see it.
    /// <c>FOR UPDATE NOWAIT</c> on this id conflicts (55P03) exactly when the row is held.
    /// </summary>
    private static async Task<bool> SessionTupleLockHeldAsync(Guid sessionId)
    {
        await using var db = LaunchFixture.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction!.GetDbTransaction();
            command.CommandText = """SELECT "Id" FROM "AgentSessions" WHERE "Id" = @id FOR UPDATE NOWAIT""";
            var id = command.CreateParameter();
            id.ParameterName = "id";
            id.Value = sessionId;
            command.Parameters.Add(id);
            try
            {
                await command.ExecuteScalarAsync();
                return false;
            }
            catch (Exception ex) when (FindPostgres(ex)?.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                return true;
            }
        }
        finally
        {
            await transaction.RollbackAsync();
        }
    }

    private static async Task<string> DescribeSessionLocksAsync(Guid sessionId)
    {
        await using var db = LaunchFixture.CreateContext();
        await db.Database.OpenConnectionAsync();
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText =
                """
                SELECT coalesce(string_agg(line, ' | '), '')
                FROM (
                  SELECT 'ctid=' || s.ctid::text || ' xmax=' || s.xmax::text AS line
                  FROM "AgentSessions" s
                  WHERE s."Id" = @id
                  UNION ALL
                  SELECT l.locktype || ':' || l.mode || ':granted=' || l.granted
                    || ':state=' || coalesce(a.state, '')
                    || ':page=' || coalesce(l.page::text, '')
                    || ':tuple=' || coalesce(l.tuple::text, '')
                    || ':q=' || left(regexp_replace(coalesce(a.query, ''), '\s+', ' ', 'g'), 80)
                  FROM pg_locks l
                  LEFT JOIN pg_stat_activity a ON a.pid = l.pid
                  LEFT JOIN pg_class c ON c.oid = l.relation
                  WHERE c.relname = 'AgentSessions'
                ) probes
                """;
            var id = command.CreateParameter();
            id.ParameterName = "id";
            id.Value = sessionId;
            command.Parameters.Add(id);
            var result = await command.ExecuteScalarAsync();
            return result as string ?? "";
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static PostgresException? FindPostgres(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
                return postgres;
        }

        return null;
    }

    /// <summary>
    /// Confirms a row lock only after the locking statement has returned, while its transaction
    /// is still open. With <see cref="CrossWait"/>, a connection that already holds one of the
    /// two rows waits (bounded) until another connection has confirmed the other row, and only
    /// then issues its second lock. That is a real crossing when the writers disagree on order,
    /// and a timeout when both take the session first.
    /// </summary>
    private sealed class ConfirmedLockBarrier : DbCommandInterceptor
    {
        [Flags]
        private enum Held
        {
            None = 0,
            Session = 1,
            Agent = 2,
        }

        private readonly ConcurrentDictionary<DbConnection, Held> _held = new();
        private readonly TaskCompletionSource _sessionLockConfirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _agentLockConfirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _firstLockConfirmed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _sessionHoldRelease = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task SessionLockConfirmed => _sessionLockConfirmed.Task;
        public Task FirstLockConfirmed => _firstLockConfirmed.Task;
        public bool ConfirmedSessionAfterExecute { get; private set; }
        public bool ConfirmedAgentAfterExecute { get; private set; }

        /// <summary>
        /// When set, the second lock on a connection waits until the opposite row is confirmed
        /// held by someone. Used by the stop/launch race. Off for the single-observer test.
        /// </summary>
        public bool CrossWait { get; init; }

        /// <summary>
        /// When set, the session-lock confirmation waits until <see cref="ReleaseSessionHold"/>
        /// so a probe can see the granted tuple lock before the observer commits.
        /// </summary>
        public bool HoldConfirmedSession { get; init; }

        public void ReleaseSessionHold() => _sessionHoldRelease.TrySetResult();

        public void Configure(DbContextOptionsBuilder builder) => builder.AddInterceptors(this);

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            var kind = Classify(command);
            if (kind != Held.None && InExplicitTransaction(eventData))
                await WaitForOppositeAsync(command, kind, cancellationToken);

            return await base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            var reader = await base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
            var kind = Classify(command);
            if (kind != Held.None && InExplicitTransaction(eventData))
            {
                NoteConfirmed(command, kind);
                await HoldConfirmedSessionAsync(kind, cancellationToken);
            }

            return reader;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command,
            CommandEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            // ExecuteUpdate of the session row takes its lock without SELECT ... FOR UPDATE.
            var kind = IsSessionUpdate(command) ? Held.Session : Held.None;
            if (kind != Held.None && InExplicitTransaction(eventData))
                await WaitForOppositeAsync(command, kind, cancellationToken);

            return await base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            DbCommand command,
            CommandExecutedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            var rows = await base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
            var kind = IsSessionUpdate(command) ? Held.Session : Held.None;
            if (kind != Held.None && InExplicitTransaction(eventData))
            {
                NoteConfirmed(command, kind);
                await HoldConfirmedSessionAsync(kind, cancellationToken);
            }

            return rows;
        }

        private async Task WaitForOppositeAsync(DbCommand command, Held kind, CancellationToken cancellationToken)
        {
            if (!CrossWait || command.Connection is null) return;
            if (!_held.TryGetValue(command.Connection, out var have)) return;
            var waitingFor = kind == Held.Session && have == Held.Agent
                ? _sessionLockConfirmed
                : kind == Held.Agent && have == Held.Session
                    ? _agentLockConfirmed
                    : null;
            if (waitingFor is null) return;

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            // The other writer's first lock is already in flight. Two seconds is enough for it
            // to confirm; a session-first pair never confirms the opposite row and this expires.
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                await waitingFor.Task.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        private void NoteConfirmed(DbCommand command, Held kind)
        {
            if (command.Connection is null) return;
            _held.AddOrUpdate(command.Connection, kind, (_, prev) => prev | kind);
            if (kind == Held.Session)
            {
                ConfirmedSessionAfterExecute = true;
                _sessionLockConfirmed.TrySetResult();
            }
            else
            {
                ConfirmedAgentAfterExecute = true;
                _agentLockConfirmed.TrySetResult();
            }

            _firstLockConfirmed.TrySetResult();
        }

        private async Task HoldConfirmedSessionAsync(Held kind, CancellationToken cancellationToken)
        {
            if (kind != Held.Session || !HoldConfirmedSession) return;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await _sessionHoldRelease.Task.WaitAsync(timeout.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }
        }

        private static bool InExplicitTransaction(CommandEventData eventData) =>
            eventData.Context?.Database.CurrentTransaction is not null;

        private static Held Classify(DbCommand command)
        {
            var text = command.CommandText;
            if (!text.Contains("FOR UPDATE", StringComparison.Ordinal))
                return Held.None;
            if (text.Contains("\"AgentSessions\"", StringComparison.Ordinal))
                return Held.Session;
            if (text.Contains("\"Agents\"", StringComparison.Ordinal))
                return Held.Agent;
            return Held.None;
        }

        private static bool IsSessionUpdate(DbCommand command)
        {
            var text = command.CommandText;
            return text.Contains("UPDATE", StringComparison.Ordinal)
                && text.Contains("\"AgentSessions\"", StringComparison.Ordinal)
                && !text.Contains("FOR UPDATE", StringComparison.Ordinal);
        }
    }

    // ---- Slice 2: /remote-control is best-effort ------------------------------------------------

    /// <summary>
    /// The incident itself, inverted. A healthy resuming orchestrator swallowed a 15-character
    /// "/remote-control" while re-rendering its history; the submitter correctly found no composer
    /// evidence, and that verdict — about a MONITORING command — failed the whole launch. Now the
    /// session stays Running, the rest of the boot sequence still happens, and the degradation is
    /// an incident instead of a dead session.
    /// </summary>
    [Test]
    public async Task Remote_control_delivery_failure_leaves_the_session_running_and_records_an_incident()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            PromptOutput = "remote-control is active",
            PromptFailure = prompt => prompt.StartsWith("/remote-control", StringComparison.Ordinal)
                ? new PromptDeliveryException("No composer evidence appeared for the typed body.")
                : null,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        fixture.WireDelivery(adapter);
        // Already Pending when the launch starts — the enqueue path refuses to type into a booting
        // TUI, so this is what the boot's closing FlushSessionAsync exists to release.
        var queued = await fixture.SeedPendingMessageAsync("queued while the session was Starting");

        await fixture.LaunchInteractiveAsync(
            remoteControlName: "Antiphon-Orchestrator",
            notes: new LaunchNotes("launch note body", null));

        adapter.Prompts.ShouldBe(
            ["/remote-control", "/remote-control", "/remote-control"],
            "slice 3 retypes the whole verified submit before giving up on it");
        adapter.Prompts.ShouldNotContain(
            p => p.StartsWith("/rename", StringComparison.Ordinal),
            "never append to a composer that may still be holding the first body");

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Running, "a monitoring command must not fail a healthy session");
        var agent = await db.Agents.SingleAsync(a => a.Id == fixture.AgentId);
        agent.Status.ShouldBe(AgentStatus.Running);

        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.SessionId.ShouldBe(fixture.SessionId);
        incident.FailureReason.ShouldBe("RemoteControlNotDelivered");
        // Incidents are the supervisor's alerts 1:1, deduped per agent+kind.
        var alert = await db.Alerts.SingleAsync(
            a => a.AgentId == fixture.AgentId
                && a.DedupKey == $"supervisor:{AgentIncidentKind.RcDegraded}:{fixture.AgentId}");
        alert.Severity.ShouldBe(AlertSeverity.Warning);

        // The launch ran to completion: the note went out and the boot's flush released the queue.
        adapter.SubmittedBodies.ShouldContain(
            ChannelPreamble.WithSessionTag("launch note body", fixture.SessionId));
        var released = await db.SessionQueuedMessages.SingleAsync(m => m.Id == queued);
        released.Status.ShouldBe(QueuedMessageStatus.Sent);
    }

    /// <summary>
    /// The other half: the command lands but the bridge never reports itself armed. That was
    /// log-only, so a session that is silently unreachable from claude.ai looked identical to a
    /// healthy one. It is an incident now — and /rename is NOT sent: Claude only syncs a title
    /// while the bridge is armed, so typing it into a connecting TUI cannot help and can only
    /// jam another slash command into the composer (CARD-0240).
    /// </summary>
    [Test]
    public async Task C514_Boot_ambiguous_arm_is_not_whole_submit_retried()
    {
        var adapter = new FakeAgentProtocolAdapter { EchoTypedInputToScreen = false, Pid = 4242 };
        var runner = new ScriptedRcRunner { AdvertiseConditional = true };
        var probe = new ScriptedRcProbe { Armed = false, StateFileFound = true };
        runner.Adapter = adapter;
        await using var fixture = await LaunchFixture.CreateAsync(adapter, s =>
        {
            s.AddSingleton<ISessionRunnerClient>(runner);
            s.AddSingleton<IRcBridgeProbe>(probe);
            s.AddScoped<IRemoteControlRecoveryStore, RemoteControlRecoveryStore>();
            s.AddSingleton<RemoteControlRecoveryService>();
        });
        adapter.RegisterOnStart = fixture.Runtime;
        adapter.AcceptedStartedAt = DateTime.UtcNow;
        await fixture.LaunchInteractiveAsync(remoteControlName: "C514-boot");
        adapter.ConditionalInputs.Count(i => i == "/remote-control").ShouldBeLessThanOrEqualTo(1);
        adapter.Prompts.Count(p => p == "/remote-control").ShouldBe(0);
    }

    [Test]
    public async Task C514_Rename_requires_armed_and_clear()
    {
        var adapter = new FakeAgentProtocolAdapter { RemoteControlMenuOpen = true, Pid = 4242 };
        var runner = new ScriptedRcRunner { AdvertiseConditional = true, Adapter = adapter };
        var probe = new ScriptedRcProbe { Armed = true, StateFileFound = true, Connections = 2 };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, s =>
        {
            s.AddSingleton<ISessionRunnerClient>(runner);
            s.AddSingleton<IRcBridgeProbe>(probe);
            s.AddScoped<IRemoteControlRecoveryStore, RemoteControlRecoveryStore>();
            s.AddSingleton<RemoteControlRecoveryService>();
        });
        adapter.RegisterOnStart = fixture.Runtime;
        await fixture.LaunchInteractiveAsync(remoteControlName: "C514-rename");
        adapter.Prompts.ShouldNotContain(p => p.StartsWith("/rename", StringComparison.Ordinal));
    }

    [Test]
    public async Task C514_Boot_work_and_notes_wait_behind_open_modal()
    {
        var adapter = new FakeAgentProtocolAdapter { RemoteControlMenuOpen = true, Pid = 4242, PromptOutput = "ok" };
        var runner = new ScriptedRcRunner { AdvertiseConditional = true, Adapter = adapter };
        var probe = new ScriptedRcProbe { Armed = false, StateFileFound = true };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, s =>
        {
            s.AddSingleton<ISessionRunnerClient>(runner);
            s.AddSingleton<IRcBridgeProbe>(probe);
            s.AddScoped<IRemoteControlRecoveryStore, RemoteControlRecoveryStore>();
            s.AddSingleton<RemoteControlRecoveryService>();
        });
        adapter.RegisterOnStart = fixture.Runtime;
        var card = await fixture.CreateCardAsync();
        await fixture.AssignAgentAsync(card);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = await fixture.StartCardSessionAsync(
            card, "original deferred work body c514", remoteControlName: "C514", kind: AgentKind.ClaudeCode,
            ct: deadline.Token);
        adapter.Prompts.ShouldNotContain("original deferred work body c514");
        await using var db = LaunchFixture.CreateContext();
        (await db.SessionQueuedMessages.AnyAsync(m =>
            m.AgentSessionId == started.SessionId && m.DeferredFromRunAttemptId == started.RunAttemptId))
            .ShouldBeTrue();
    }

    [Test]
    public async Task C514_Deferred_original_work_is_durable_before_launch_yields()
    {
        await C514_Boot_work_and_notes_wait_behind_open_modal();
    }

    [Test]
    public async Task C514_Deferred_boot_has_no_first_output_timeout_or_success()
    {
        var adapter = new FakeAgentProtocolAdapter { RemoteControlMenuOpen = true, Pid = 4242 };
        var runner = new ScriptedRcRunner { AdvertiseConditional = true, Adapter = adapter };
        var probe = new ScriptedRcProbe { Armed = true, StateFileFound = true };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, s =>
        {
            s.AddSingleton<ISessionRunnerClient>(runner);
            s.AddSingleton<IRcBridgeProbe>(probe);
            s.AddScoped<IRemoteControlRecoveryStore, RemoteControlRecoveryStore>();
            s.AddSingleton<RemoteControlRecoveryService>();
        });
        adapter.RegisterOnStart = fixture.Runtime;
        var card = await fixture.CreateCardAsync();
        await fixture.AssignAgentAsync(card);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = await fixture.StartCardSessionAsync(
            card, "deferred work must not time out c514", remoteControlName: "C514", kind: AgentKind.ClaudeCode,
            ct: deadline.Token);
        await using var db = LaunchFixture.CreateContext();
        var attempt = await db.RunAttempts.SingleAsync(a => a.Id == started.RunAttemptId);
        attempt.Phase.ShouldNotBe(RunPhase.TimedOut);
        attempt.Phase.ShouldNotBe(RunPhase.Succeeded);
        attempt.CompletedAt.ShouldBeNull();
    }

    [Test]
    public async Task C514_Deferred_run_cannot_report_success()
    {
        await C514_Deferred_boot_has_no_first_output_timeout_or_success();
    }

    [Test]
    public async Task C514_Unknown_rc_without_menu_preserves_best_effort_work()
    {
        var adapter = new FakeAgentProtocolAdapter { Pid = 4242, PromptOutput = "work landed" };
        var runner = new ScriptedRcRunner { AdvertiseConditional = true, Adapter = adapter };
        var probe = new ScriptedRcProbe { StateFileFound = false };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, s =>
        {
            s.AddSingleton<ISessionRunnerClient>(runner);
            s.AddSingleton<IRcBridgeProbe>(probe);
            s.AddScoped<IRemoteControlRecoveryStore, RemoteControlRecoveryStore>();
            s.AddSingleton<RemoteControlRecoveryService>();
        });
        adapter.RegisterOnStart = fixture.Runtime;
        var card = await fixture.CreateCardAsync();
        await fixture.AssignAgentAsync(card);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = await fixture.StartCardSessionAsync(
            card, "best effort work prompt c514", remoteControlName: "C514", kind: AgentKind.ClaudeCode,
            ct: deadline.Token);
        adapter.Prompts.ShouldContain("best effort work prompt c514");
        adapter.Prompts.ShouldNotContain("/remote-control");
        await using var db = LaunchFixture.CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == started.SessionId)).Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task Remote_control_that_never_arms_records_an_incident_and_does_not_rename()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "some output, but never the marker" };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        adapter.Prompts.ShouldBe(["/remote-control"]);
        adapter.Prompts.ShouldNotContain(p => p.StartsWith("/rename", StringComparison.Ordinal));

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded);
        incident.FailureReason.ShouldBe("RemoteControlNotArmed");
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.Message.ShouldContain("armed");
    }

    /// <summary>
    /// Card path: RC accepts, never arms, and the actual work body still goes out after setup
    /// gives up. A failed monitor bootstrap must not convert an otherwise-deliverable work
    /// prompt into a hung or silently-healthy-looking launch.
    /// </summary>
    [Test]
    public async Task Card_launch_unarmed_remote_control_still_delivers_the_work_prompt()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "working, but never the armed marker" };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var card = await fixture.CreateCardAsync();
        await fixture.AssignAgentAsync(card);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = await fixture.StartCardSessionAsync(
            card, "do the work", remoteControlName: "Card Agent", kind: AgentKind.ClaudeCode,
            ct: deadline.Token);

        adapter.Prompts.ShouldBe(["/remote-control", "do the work"]);
        adapter.Prompts.ShouldNotContain(p => p.StartsWith("/rename", StringComparison.Ordinal));

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == started.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        var attempt = await db.RunAttempts.SingleAsync(a => a.Id == started.RunAttemptId);
        attempt.Phase.ShouldBe(RunPhase.Succeeded);
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.FailureReason.ShouldBe("RemoteControlNotArmed");
        incident.SessionId.ShouldBe(started.SessionId);
    }

    /// <summary>
    /// The actual CARD-0240 deadline leak: a snapshot call that never returns. The polling loop
    /// could only check its deadline BETWEEN snapshots; a hung HTTP GetResult() held the launch
    /// forever. The async snapshot must honor the supplied token so the outer RC budget releases
    /// the launch, records the degradation, skips /rename, and still reaches the work prompt.
    /// </summary>
    [Test]
    public async Task Hung_raw_snapshot_during_rc_arm_wait_is_bounded_and_reaches_the_work_prompt()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            PromptOutput = "some output, but never the marker",
            HangRawSnapshotUntilCanceled = true,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var card = await fixture.CreateCardAsync();
        await fixture.AssignAgentAsync(card);

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var started = await fixture.StartCardSessionAsync(
            card, "do the work", remoteControlName: "Card Agent", kind: AgentKind.ClaudeCode,
            ct: deadline.Token);

        adapter.Prompts.ShouldBe(["/remote-control", "do the work"]);
        adapter.Prompts.ShouldNotContain(p => p.StartsWith("/rename", StringComparison.Ordinal));

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == started.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        var attempt = await db.RunAttempts.SingleAsync(a => a.Id == started.RunAttemptId);
        attempt.Phase.ShouldBe(RunPhase.Succeeded);
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded);
        incident.Severity.ShouldBe(AlertSeverity.Warning);
        incident.FailureReason.ShouldBe("RemoteControlNotArmed");
    }

    /// <summary>
    /// Cancelling the launch itself is not an RC timeout. The local setup CTS is linked to the
    /// caller token; expiry of that caller token must propagate, never be rewritten as RcDegraded.
    /// </summary>
    [Test]
    public async Task External_cancellation_during_rc_setup_is_not_reported_as_degraded()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            PromptOutput = "some output, but never the marker",
            HangRawSnapshotUntilCanceled = true,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        using var cts = new CancellationTokenSource();

        var launch = fixture.LaunchInteractiveAsync(
            remoteControlName: "Antiphon-Orchestrator", ct: cts.Token);

        var waitUntil = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (adapter.Prompts.Count == 0 && !launch.IsCompleted && DateTime.UtcNow < waitUntil)
            await Task.Delay(10);
        adapter.Prompts.Count.ShouldBeGreaterThan(0, "the RC command should have been typed before we cancel");
        cts.Cancel();

        await Should.ThrowAsync<OperationCanceledException>(launch);

        await using var db = LaunchFixture.CreateContext();
        (await db.AgentIncidents.CountAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded))
            .ShouldBe(0);
    }

    // ---- CARD-0292 S1/S2: skip /remote-control on a live bridge; Esc a standing menu ----------

    [Test]
    public async Task Boot_arm_cancels_a_leftover_queued_remote_control()
    {
        // CARD-0354: health-watch leftover on the persistent session must not be flushed after
        // boot just armed. Delivering it again opens the management menu and used to kill.
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "remote-control is active" };
        var probe = new CountingRcProbe { Armed = false };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter, s => s.AddSingleton<IRcBridgeProbe>(probe));
        var queue = fixture.Services.GetRequiredService<SessionMessageQueueService>();
        await queue.EnqueueAsync(
            fixture.SessionId, "/remote-control", MessageSendMode.WhenIdle, CancellationToken.None);

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        adapter.Prompts.ShouldBe(["/remote-control", "/rename Antiphon-Orchestrator"]);
        await using var db = LaunchFixture.CreateContext();
        var leftover = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == fixture.SessionId);
        leftover.Status.ShouldBe(QueuedMessageStatus.Pending);
        leftover.Origin.ShouldBe(QueuedMessageOrigin.Ui);
        leftover.Body.ShouldBe("/remote-control");
    }

    [Test]
    public async Task Resume_with_an_already_armed_bridge_skips_remote_control_and_still_renames()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "remote-control is active" };
        var probe = new CountingRcProbe { Armed = true };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter, s => s.AddSingleton<IRcBridgeProbe>(probe));

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator", resume: true);

        probe.Calls.ShouldBeGreaterThan(0, "a resume must poll the child pid's own state file");
        probe.LastPid.ShouldBe(adapter.Pid);
        adapter.Prompts.ShouldBe(["/rename Antiphon-Orchestrator"]);
        adapter.Prompts.ShouldNotContain("/remote-control");

        await using var db = LaunchFixture.CreateContext();
        (await db.AgentIncidents.CountAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded))
            .ShouldBe(0);
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task Resume_unarmed_falls_through_and_sends_remote_control_as_today()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "remote-control is active" };
        var probe = new CountingRcProbe { Armed = false };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter, s => s.AddSingleton<IRcBridgeProbe>(probe));

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator", resume: true);

        probe.Calls.ShouldBeGreaterThan(0);
        adapter.Prompts.ShouldBe(["/remote-control", "/rename Antiphon-Orchestrator"]);
    }

    [Test]
    public async Task Fresh_launch_never_probes_the_bridge()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "remote-control is active" };
        var probe = new CountingRcProbe { Armed = true };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter, s => s.AddSingleton<IRcBridgeProbe>(probe));

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        probe.Calls.ShouldBeGreaterThan(0, "D-1: fresh launches probe before an automatic arm");
        adapter.Prompts.ShouldBe(["/rename Antiphon-Orchestrator"]);
        adapter.Prompts.ShouldNotContain("/remote-control");
    }

    [Test]
    public async Task Resume_probe_throw_degrades_to_the_send_path_and_the_launch_survives()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "remote-control is active" };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter, s => s.AddSingleton<IRcBridgeProbe>(new ThrowingRcProbe()));

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator", resume: true);

        adapter.Prompts.ShouldBe(["/remote-control", "/rename Antiphon-Orchestrator"]);
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task Unarmed_branch_with_the_management_menu_on_screen_escapes_and_renames_without_degrading()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            PromptOutput = "some output, but never the marker",
            RemoteControlMenuOpen = true,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        adapter.Prompts.ShouldBeEmpty();
        adapter.Prompts.ShouldNotContain(p => p.StartsWith("/rename", StringComparison.Ordinal));

        await using var db = LaunchFixture.CreateContext();
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded);
        incident.FailureReason.ShouldBe("RemoteControlMenuPresent");
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task Catch_path_with_the_management_menu_escapes_names_it_and_skips_rename()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            RemoteControlMenuOpen = true,
            PromptFailure = prompt => prompt.StartsWith("/remote-control", StringComparison.Ordinal)
                ? new PromptDeliveryException("No composer evidence appeared for the typed body.")
                : null,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        adapter.Prompts.ShouldBeEmpty();
        adapter.Prompts.ShouldNotContain(p => p.StartsWith("/rename", StringComparison.Ordinal));

        await using var db = LaunchFixture.CreateContext();
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded);
        incident.FailureReason.ShouldBe("RemoteControlMenuPresent");
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
    }

    private sealed class CountingRcProbe : IRcBridgeProbe
    {
        public bool Armed { get; set; }
        public int Calls { get; private set; }
        public int? LastPid { get; private set; }

        public RcProbeResult Probe(int pid)
        {
            Calls++;
            LastPid = pid;
            return new RcProbeResult(Armed, BridgeConnections: Armed ? 2 : 0, StateFileFound: true);
        }
    }

    private sealed class ThrowingRcProbe : IRcBridgeProbe
    {
        public RcProbeResult Probe(int pid) =>
            throw new InvalidOperationException("bridge probe exploded");
    }

    /// <summary>
    /// The line slice 2 must not cross: the card WORK prompt is the session's purpose, so its
    /// delivery failure still fails the launch — now with the process killed on the way out.
    /// </summary>
    [Test]
    public async Task Card_work_prompt_delivery_failure_still_fails_the_launch()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            PromptOutput = "remote-control is active",
            PromptFailure = prompt => prompt.StartsWith('/')
                ? null
                : new PromptDeliveryException("No composer evidence appeared for the work prompt."),
        };
        var probe = new CountingRcProbe { Armed = false };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter, s => s.AddSingleton<IRcBridgeProbe>(probe));
        var card = await fixture.CreateCardAsync();

        var start = fixture.StartCardSessionAsync(
            card, "do the work", remoteControlName: "Card Agent", kind: AgentKind.ClaudeCode);

        await Should.ThrowAsync<PromptDeliveryException>(start);
        // The work prompt gets slice 3's retries too, and this session is brand new — no transcript
        // file exists yet, so there is no ground truth to late-confirm against and the launch fails.
        adapter.Prompts.ShouldBe(
            ["/remote-control", "/rename Card Agent", "do the work", "do the work", "do the work"]);
        adapter.Lifecycle.ShouldBe(["Kill", "Dispose"]);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.CardId == card);
        session.Status.ShouldBe(SessionStatus.Failed);
    }

    /// <summary>
    /// CARD-0133 S1b-A: a Codex boot prompt that fails with the body still in the composer must
    /// not be re-typed (CARD-0056 / CARD-0108: splicing a second copy onto the first). The launch
    /// catch still kills; the session is Failed with the real reason instead of waiting out the
    /// 300 s turn-complete timeout.
    /// </summary>
    [Test]
    public async Task Codex_prompt_failure_with_composer_may_hold_body_writes_once_kills_and_fails()
    {
        var adapter = new FakeAgentProtocolAdapter
        {
            PromptFailure = _ => new PromptDeliveryException(
                "The composer STILL SHOWS the body, so it is holding an unsubmitted prompt.",
                composerMayHoldBody: true),
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var card = await fixture.CreateCardAsync();

        var start = fixture.StartCardSessionAsync(card, "do the work", kind: AgentKind.Codex);

        await Should.ThrowAsync<PromptDeliveryException>(start);
        adapter.Prompts.ShouldBe(["do the work"], "ComposerMayHoldBody skips the remaining re-types");
        adapter.Lifecycle.ShouldBe(["Kill", "Dispose"]);
        adapter.Killed.ShouldBeTrue();

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.CardId == card);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.TerminationSource.ShouldBe(SessionTerminationSource.SystemRequest);
        var attempt = await db.RunAttempts.SingleAsync(a => a.CardId == card);
        attempt.Phase.ShouldBe(RunPhase.Failed);
    }

    // ---- Slice 3: boot retry + transcript late-confirm ------------------------------------------

    /// <summary>
    /// The fix the capture actually supports. cefed08a's replacement, resuming the SAME
    /// conversation 60 seconds later, armed on its first try — so the swallow is transient and
    /// re-typing is what beats it. Re-typing is safe because the exception means no composer
    /// evidence appeared: the composer is not holding the body, so this cannot double-submit.
    /// </summary>
    [Test]
    public async Task A_swallowed_boot_prompt_is_retyped_and_the_second_attempt_lands()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "remote-control is active" };
        var probe = new CountingRcProbe { Armed = false };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter, s => s.AddSingleton<IRcBridgeProbe>(probe));
        var typed = 0;
        adapter.PromptFailure = prompt =>
            prompt.StartsWith("/remote-control", StringComparison.Ordinal) && ++typed == 1
                ? new PromptDeliveryException("No composer evidence appeared for the typed body.")
                : null;

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        adapter.Prompts.ShouldBe(
            ["/remote-control", "/remote-control", "/rename Antiphon-Orchestrator"]);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        (await db.AgentIncidents.Where(i => i.AgentId == fixture.AgentId).ToListAsync())
            .ShouldBeEmpty("a retry that succeeded is not a degradation");
    }

    /// <summary>
    /// The residual case the retries cannot see: the command really did submit, and only the screen
    /// reads were blind. Claude records a local slash command as a
    /// <c>&lt;command-name&gt;</c> wrapper, and that record past the pre-attempt baseline is ground
    /// truth — so the launch proceeds as delivered (the <c>/rename</c> goes out) instead of
    /// degrading a session that is, in fact, fully monitored.
    /// </summary>
    [Test]
    public async Task Exhausted_boot_retries_are_late_confirmed_by_the_transcript_record()
    {
        var adapter = new FakeAgentProtocolAdapter();
        var probe = new CountingRcProbe { Armed = false };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter, s => s.AddSingleton<IRcBridgeProbe>(probe));
        // A resumed session with a day of ingestion behind it — the observability gate CARD-0055
        // scoped fresh boots out of. Complete turn, so the launch writes no restart boundary.
        await fixture.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "yesterday's work");
        await fixture.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        var typed = 0;
        adapter.PromptFailure = prompt =>
        {
            if (!prompt.StartsWith("/remote-control", StringComparison.Ordinal))
                return null;
            if (++typed == LaunchFixture.BootPromptAttempts)
            {
                // The command DID run — which is why the TUI prints the armed marker and Claude
                // writes the wrapper. Only the composer echo was never seen. Blocking on purpose:
                // the row must be committed before the retry loop's confirm poll reads it.
                adapter.Emit("remote-control is active");
                fixture.InsertTranscriptEntryAsync(
                        TranscriptKinds.UserPrompt, RemoteControlWrapper, timestamp: DateTime.UtcNow)
                    .GetAwaiter().GetResult();
            }

            return new PromptDeliveryException("No composer evidence appeared for the typed body.");
        };

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        adapter.Prompts.ShouldBe([
            "/remote-control", "/remote-control", "/remote-control", "/rename Antiphon-Orchestrator"
        ], "the confirmed command lets the launch continue to the rename it used to skip");

        await using var db = LaunchFixture.CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId)).Status
            .ShouldBe(SessionStatus.Running);
        (await db.AgentIncidents.Where(i => i.AgentId == fixture.AgentId).ToListAsync())
            .ShouldBeEmpty("the command was delivered; only our screen reads were blind");
    }

    /// <summary>
    /// The false positive the late-confirm must never produce. A <c>--resume</c> re-ingests the
    /// conversation's copied history — which contains the PREVIOUS boot's own
    /// <c>/remote-control</c> wrapper, arriving with a sequence past our baseline because backfill
    /// rebases unseen entries onto the end. The record's own timestamp is what tells the two apart.
    /// </summary>
    [Test]
    public async Task A_previous_boots_own_command_record_never_confirms_this_one()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await fixture.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, "yesterday's work");
        await fixture.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");

        var typed = 0;
        adapter.PromptFailure = prompt =>
        {
            if (!prompt.StartsWith("/remote-control", StringComparison.Ordinal))
                return null;
            if (++typed == LaunchFixture.BootPromptAttempts)
            {
                fixture.InsertTranscriptEntryAsync(
                        TranscriptKinds.UserPrompt,
                        RemoteControlWrapper,
                        timestamp: DateTime.UtcNow.AddDays(-3))
                    .GetAwaiter().GetResult();
            }

            return new PromptDeliveryException("No composer evidence appeared for the typed body.");
        };

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        adapter.Prompts.ShouldNotContain(p => p.StartsWith("/rename", StringComparison.Ordinal));

        await using var db = LaunchFixture.CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId)).Status
            .ShouldBe(SessionStatus.Running, "degrading still never fails a healthy session");
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded);
        incident.FailureReason.ShouldBe("RemoteControlNotDelivered");
    }

    /// <summary>
    /// The observability gate, and why CARD-0055's boot scope-out still stands for fresh sessions:
    /// with no transcript at baseline time there is no floor, so a record appearing during the
    /// attempts proves nothing about which write produced it. Same seeded record as the confirming
    /// test above — the ONLY difference is that this session had no transcript to measure against.
    /// </summary>
    [Test]
    public async Task A_session_with_no_transcript_at_baseline_never_late_confirms()
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);

        var typed = 0;
        adapter.PromptFailure = prompt =>
        {
            if (!prompt.StartsWith("/remote-control", StringComparison.Ordinal))
                return null;
            if (++typed == LaunchFixture.BootPromptAttempts)
            {
                fixture.InsertTranscriptEntryAsync(
                        TranscriptKinds.UserPrompt, RemoteControlWrapper, timestamp: DateTime.UtcNow)
                    .GetAwaiter().GetResult();
            }

            return new PromptDeliveryException("No composer evidence appeared for the typed body.");
        };

        await fixture.LaunchInteractiveAsync(remoteControlName: "Antiphon-Orchestrator");

        adapter.Prompts.ShouldBe(["/remote-control", "/remote-control", "/remote-control"]);

        await using var db = LaunchFixture.CreateContext();
        (await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId)).Status
            .ShouldBe(SessionStatus.Running);
        var incident = await db.AgentIncidents.SingleAsync(
            i => i.AgentId == fixture.AgentId && i.Kind == AgentIncidentKind.RcDegraded);
        incident.FailureReason.ShouldBe("RemoteControlNotDelivered");
    }

    /// <summary>What Claude really writes to the JSONL when a local slash command runs.</summary>
    private const string RemoteControlWrapper =
        "<command-name>/remote-control</command-name>\n"
        + "            <command-message>remote-control</command-message>\n"
        + "            <command-args></command-args>";

    // ---- CARD-0025: spawn prompt spill ----------------------------------------------------------

    private static string OversizedSpawnPrompt() =>
        "Work on card CARD-0025: Leaky launch\n\nDescription:\n" + new string('a', 2_000);

    [Test]
    public async Task An_oversized_spawn_prompt_is_typed_as_a_pointer_and_the_file_holds_the_original()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "working" };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var card = await fixture.CreateCardAsync();
        var prompt = OversizedSpawnPrompt();
        System.Text.Encoding.UTF8.GetByteCount(prompt).ShouldBeGreaterThan(900);

        var started = await fixture.StartCardSessionAsync(card, prompt);

        var typed = adapter.Prompts.ShouldHaveSingleItem();
        typed.ShouldContain(TypedBodySpill.PointerHeadline);
        typed.ShouldNotBe(prompt);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == started.SessionId);
        session.Status.ShouldBe(SessionStatus.Running);
        var attempt = await db.RunAttempts.SingleAsync(a => a.Id == started.RunAttemptId);
        attempt.Prompt.ShouldBe(prompt, "RunAttempt.Prompt is the work record, not the typed pointer");

        var stem = $"spawn-{started.SessionId.ToString("N")[..8]}";
        var spill = TypedBodySpill.InboxAbsolutePath(session.Cwd, stem);
        File.Exists(spill).ShouldBeTrue();
        File.ReadAllText(spill).ShouldBe(prompt);
        typed.ShouldContain(TypedBodySpill.InboxRelativePath(stem));
    }

    [Test]
    public async Task A_small_spawn_prompt_is_typed_whole_with_no_spill_file()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "working" };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var card = await fixture.CreateCardAsync();
        const string prompt = "do the work";

        var started = await fixture.StartCardSessionAsync(card, prompt);

        adapter.Prompts.ShouldBe([prompt]);
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == started.SessionId);
        Directory.Exists(Path.Combine(session.Cwd, ".antiphon", "inbox")).ShouldBeFalse();
        (await db.RunAttempts.SingleAsync(a => a.Id == started.RunAttemptId)).Prompt.ShouldBe(prompt);
        session.Status.ShouldBe(SessionStatus.Running);
    }

    [Test]
    public async Task A_spill_file_write_failure_on_boot_types_the_original_and_does_not_block_launch()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "working" };
        await using var fixture = await LaunchFixture.CreateAsync(
            adapter,
            s => s.AddSingleton<IWorktreeManager>(new BlockAntiphonDirWorktreeManager()));
        var card = await fixture.CreateCardAsync();
        var prompt = OversizedSpawnPrompt();

        var started = await fixture.StartCardSessionAsync(card, prompt);

        adapter.Prompts.ShouldBe([prompt], "filesystem failure types the body inline rather than blocking");
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == started.SessionId);
        session.Status.ShouldBe(SessionStatus.Running, "a spill-file failure must not fail the launch");
        (await db.RunAttempts.SingleAsync(a => a.Id == started.RunAttemptId)).Prompt.ShouldBe(prompt);
    }

    [Test]
    public async Task A_remote_control_name_on_a_non_capable_kind_types_nothing()
    {
        var adapter = new FakeAgentProtocolAdapter { PromptOutput = "working" };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var card = await fixture.CreateCardAsync();

        var started = await fixture.StartCardSessionAsync(
            card, "do the work", remoteControlName: "Card Agent", kind: AgentKind.Grok);

        adapter.Prompts.ShouldBe(["do the work"]);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == started.SessionId);
        session.AgentKind.ShouldBe(AgentKind.Grok);
        (await db.AgentIncidents.CountAsync(i =>
            i.Kind == AgentIncidentKind.RcDegraded
            && (i.SessionId == started.SessionId || i.AgentId == fixture.AgentId))).ShouldBe(0);
    }

    /// <summary>
    /// Creates the worktree, then plants a FILE at <c>.antiphon</c> so the spill helper cannot
    /// create <c>.antiphon/inbox/</c>.
    /// </summary>
    private sealed class BlockAntiphonDirWorktreeManager : IWorktreeManager
    {
        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
        {
            var worktreePath = Path.Combine(repoPath, $"card-{cardId}");
            Directory.CreateDirectory(worktreePath);
            File.WriteAllText(Path.Combine(worktreePath, ".antiphon"), "blocker");
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(
                new WorktreeInfo(cardId, repoPath, worktreePath, $"feat/card-{cardId}", baseRef, now, now));
        }

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }

    // ---- Fixture --------------------------------------------------------------------------------

    /// <summary>
    /// One agent, one cardless session in Starting, and (on demand) one card graph, over the shared
    /// <see cref="BridgeQueueHarness"/> service graph — which already carries the supervisor, alert
    /// and queue services the degraded path records through. The harness's own session is left
    /// alone; these tests launch into a session of their own so the adapter can register itself in
    /// the runtime without colliding with the harness's.
    /// </summary>
    private static async Task SetSessionKindAsync(Guid sessionId, AgentKind kind)
    {
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
        session.AgentKind = kind;
        await db.SaveChangesAsync();
    }

    private static async Task SetSessionBackendAsync(Guid sessionId, SessionBackend backend)
    {
        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
        session.SessionBackend = backend;
        await db.SaveChangesAsync();
    }

    private static async Task AssertGrokRawArgsRefused(IReadOnlyList<string> args)
    {
        var adapter = new FakeAgentProtocolAdapter();
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        await SetSessionKindAsync(fixture.SessionId, AgentKind.Grok);
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-grok-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(grokHome);
        try
        {
            var spec = new AgentLaunchSpec(
                "fake", AgentKind.Grok, "fake",
                args,
                new Dictionary<string, string> { ["GROK_HOME"] = grokHome },
                fixture.Workspace, 120, 30);
            if (OperatingSystem.IsWindows())
            {
                var ex = await Should.ThrowAsync<ConflictException>(
                    () => fixture.LaunchInteractiveAsync(spec: spec));
                ex.Code.ShouldBe(GrokRulesArgvPolicy.ProblemCode);
                adapter.Started.ShouldBeFalse();
            }
            else
            {
                await fixture.LaunchInteractiveAsync(spec: spec);
                adapter.Started.ShouldBeTrue();
                foreach (var arg in args)
                    adapter.StartedArgs.ShouldContain(arg);
                await using var db = LaunchFixture.CreateContext();
                var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
                session.Status.ShouldBe(SessionStatus.Running);
                (session.FailureReason ?? "").ShouldNotContain(GrokRulesArgvPolicy.ProblemCode);
                session.FailureReason.ShouldBeNull();
            }
        }
        finally
        {
            try { Directory.Delete(grokHome, recursive: true); } catch { /* best effort */ }
        }
    }

    private static AgentLaunchSpec GrokSpec(string cwd, string grokHome) =>
        new("fake", AgentKind.Grok, "fake", [],
            new Dictionary<string, string> { ["GROK_HOME"] = grokHome },
            cwd, 120, 30);

    [Test]
    [Arguments("start", false)]
    [Arguments("start", true)]
    [Arguments("ready", false)]
    [Arguments("ready", true)]
    public async Task Launch_timeout_is_infrastructure_but_requested_cancellation_has_no_failure_outcome(string gate, bool requested)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var readyGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new FakeAgentProtocolAdapter
        {
            ThrowOnStartFactory = () => { entered.TrySetResult(); return null; },
            StartGate = gate == "start" ? startGate : null,
            ReadyHold = gate == "ready" ? readyGate : null,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        using var caller = new CancellationTokenSource();
        var launch = fixture.LaunchInteractiveAsync(resume: true, ct: caller.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            if (gate == "ready")
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                while (!adapter.Started) await Task.Delay(10, deadline.Token);
            }
            if (requested) caller.Cancel();
            else if (gate == "start") startGate.TrySetException(new TaskCanceledException("synthetic adapter timeout"));
            else readyGate.TrySetException(new TaskCanceledException("synthetic readiness timeout"));
            await Should.ThrowAsync<OperationCanceledException>(launch);
            adapter.Killed.ShouldBeTrue(); adapter.Disposed.ShouldBeTrue();
            await using var verify = LaunchFixture.CreateContext();
            var session = (await verify.AgentSessions.FindAsync(fixture.SessionId))!;
            session.RestartFailureKind.ShouldBe(requested ? null : RestartFailureKind.Infrastructure);
            session.InteractiveLaunchCompletedAt.ShouldBeNull();
            var state = await verify.AgentSupervisionStates.FindAsync(fixture.AgentId);
            if (state is not null)
            {
                state.ConsecutiveFailures.ShouldBe(0); state.RestartBackoffFailures.ShouldBe(0);
                state.ContinuityHeldAt.ShouldBeNull();
            }
        }
        finally
        {
            startGate.TrySetResult(); readyGate.TrySetResult(true);
            try { await launch; } catch (OperationCanceledException) { }
        }
    }

    [Test]
    public async Task Runner_500_longer_than_both_text_columns_still_records_a_failed_session()
    {
        var message = "Session runner returned 500: " + new string('M', 4500);
        message.Length.ShouldBeGreaterThan(4000);

        var interactive = new FakeAgentProtocolAdapter { ThrowOnStart = new HttpRequestException(message) };
        await using (var fixture = await LaunchFixture.CreateAsync(interactive))
        {
            await Should.ThrowAsync<HttpRequestException>(fixture.LaunchInteractiveAsync());
            await using var db = LaunchFixture.CreateContext();
            var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            session.Status.ShouldBe(SessionStatus.Failed);
            session.FailureReason.ShouldNotBeNull();
            session.FailureReason.Length.ShouldBe(2000);
            session.FailureReason.ShouldEndWith("…");
            session.FailureReason.ShouldStartWith("Session runner returned 500:");
            (await db.Agents.SingleAsync(a => a.Id == fixture.AgentId)).Status.ShouldBe(AgentStatus.Failed);
        }

        var cardAdapter = new FakeAgentProtocolAdapter { ThrowOnStart = new HttpRequestException(message) };
        await using var cardFixture = await LaunchFixture.CreateAsync(cardAdapter);
        var cardId = await cardFixture.CreateCardAsync();
        await Should.ThrowAsync<HttpRequestException>(cardFixture.StartCardSessionAsync(cardId, "boot-must-not-be-sent"));
        await using var cardDb = LaunchFixture.CreateContext();
        var cardSession = await cardDb.AgentSessions.SingleAsync(s => s.CardId == cardId);
        cardSession.Status.ShouldBe(SessionStatus.Failed);
        cardSession.FailureReason.ShouldNotBeNull();
        cardSession.FailureReason.Length.ShouldBe(2000);
        cardSession.FailureReason.ShouldEndWith("…");
        var attempt = await cardDb.RunAttempts.SingleAsync(a => a.CardId == cardId);
        attempt.Phase.ShouldBe(RunPhase.Failed);
        attempt.ErrorDetails.ShouldNotBeNull();
        attempt.ErrorDetails.Length.ShouldBe(4000);
        attempt.ErrorDetails.ShouldEndWith("…");
        attempt.ErrorDetails.ShouldStartWith("Session runner returned 500:");
    }

    [Test]
    public async Task Runner_500_argv_sentinel_is_absent_from_the_body_the_failure_reason_and_the_server_log(CancellationToken ct)
    {
        const string marker = "GROK-RULES-ARGV-SENTINEL-2dec24ba";
        var sentinel = marker + new string('Q', 3000 - marker.Length);
        var message = $"Could not start terminal process grok --append-system-prompt {sentinel} --session-id keep-me";
        var body = await PostUnmappedLaunchAsync(message, ct);
        body.ShouldNotContain(marker);
        body.ShouldNotContain(sentinel);
        using var json = JsonDocument.Parse(body);
        var detail = json.RootElement.GetProperty("detail").GetString();
        detail.ShouldNotBeNull();
        detail.ShouldContain("<redacted 3000 chars>");
        detail.Length.ShouldBeLessThanOrEqualTo(512);

        var response = new HttpResponseMessage(HttpStatusCode.InternalServerError)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/problem+json"),
        };
        var launchError = await Should.ThrowAsync<HttpRequestException>(
            () => SessionRunnerHttpClient.ThrowForRunnerProblemAsync(response, CancellationToken.None));
        launchError.Message.ShouldNotContain(marker);

        var logs = new CollectingLoggerProvider();
        var adapter = new FakeAgentProtocolAdapter { ThrowOnStart = launchError };
        await using var fixture = await LaunchFixture.CreateAsync(adapter, services =>
            services.AddLogging(builder => builder.AddProvider(logs)));
        await Should.ThrowAsync<HttpRequestException>(fixture.LaunchInteractiveAsync());

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.Status.ShouldBe(SessionStatus.Failed);
        session.FailureReason.ShouldNotBeNull();
        session.FailureReason.ShouldNotContain(marker);
        session.FailureReason.ShouldNotContain(sentinel);
        session.FailureReason.ShouldContain("<redacted 3000 chars>");
        var recorded = string.Join('\n', logs.Lines);
        recorded.ShouldContain("Failed to start interactive agent session");
        recorded.ShouldNotContain(marker);
        recorded.ShouldNotContain(sentinel);
    }

    /// <summary>
    /// CARD-1508. A natural process exit keeps its code. The fatal pre-prompt clause is appended
    /// onto that sentence and then into the task reason and the caller note. It is not a sign-in
    /// or quota hold, and the ready failure still throws the generic not-ready sentence.
    /// </summary>
    [Test]
    [Timeout(60_000)]
    public async Task Fatal_account_bootstrap_outcome_is_kept_on_the_failed_session_and_caller_note(
        CancellationToken cancellationToken)
    {
        const string outcome =
            "AccountBootstrap: account/read failed during TUI bootstrap: account/read failed: workspace routing discovery timed out (code -32603); elapsedMs=43954; capture=/tmp/antiphon-codex-startup/codex-startup-example.txt; exitCode=1";
        var adapter = new FakeAgentProtocolAdapter
        {
            ReadyResult = false,
            StartupFailureOutcome = outcome,
        };
        await using var fixture = await LaunchFixture.CreateAsync(adapter);
        var crashedAt = DateTime.UtcNow.AddMinutes(-1);
        const string crash = "Process exited (ProcessExited, code 1).";
        await using (var seed = LaunchFixture.CreateContext())
        {
            var row = await seed.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
            row.TerminationSource = SessionTerminationSource.ProcessExit;
            row.FailureReason = crash;
            row.ExitCode = 1;
            row.EndedAt = crashedAt;
            await seed.SaveChangesAsync();
        }

        var thrown = await Should.ThrowAsync<Exception>(() => fixture.LaunchInteractiveAsync(ct: cancellationToken));
        thrown.GetBaseException().Message.ShouldContain(AgentSessionService.NotReadyBase);

        await using var db = LaunchFixture.CreateContext();
        var session = await db.AgentSessions.SingleAsync(s => s.Id == fixture.SessionId);
        session.TerminationSource.ShouldBe(SessionTerminationSource.ProcessExit);
        session.ExitCode.ShouldBe(1);
        session.LaunchBlock.ShouldBeNull();
        session.EndedAt.ShouldNotBeNull();
        session.EndedAt!.Value.ShouldBe(crashedAt, TimeSpan.FromSeconds(1));
        session.FailureReason.ShouldNotBeNull();
        session.FailureReason.ShouldStartWith(crash);
        session.FailureReason.ShouldContain("AccountBootstrap:");
        session.FailureReason.ShouldContain("workspace routing discovery timed out (code -32603)");
        session.FailureReason.ShouldContain("elapsedMs=43954");
        session.FailureReason.ShouldContain("capture=/tmp/antiphon-codex-startup/codex-startup-example.txt");
        session.FailureReason.ShouldContain("code 1");
        session.FailureReason.ShouldNotContain("quota");
        session.FailureReason.ShouldNotContain("usage limit");
        session.FailureReason.ShouldNotContain("Please sign in");

        var verdict = AgentTaskLiveness.ClassifyFailure(
            fixture.SessionId,
            new AgentTaskLiveness.SessionSnapshot(
                session.Status, session.EndedAt, session.FailureReason,
                session.TerminationSource, session.ExitCode, session.LaunchBlock),
            hasTranscriptEntries: false);
        verdict.FailureCode.ShouldNotBe(AgentTaskFailureCode.AuthenticationRequired);
        verdict.FailureCode.ShouldBeNull();
        verdict.Reason.ShouldContain("workspace routing discovery timed out (code -32603)");
        verdict.Reason.ShouldContain("code 1");
        verdict.Reason.ShouldContain("elapsedMs=43954");

        var task = new AgentTask
        {
            Id = Guid.NewGuid(),
            Title = "CARD-1508",
            Status = AgentTaskStatus.Failed,
            FailureReason = verdict.Reason,
        };
        var note = DelegationReportFormatter.BuildCompletionNote(task, new DelegationSettings(), verdict.Reason);
        note.Body.ShouldContain("workspace routing discovery timed out (code -32603)");
        note.Body.ShouldContain("elapsedMs=43954");
        note.Body.ShouldContain("capture=/tmp/antiphon-codex-startup/codex-startup-example.txt");
        note.Body.ShouldNotContain("AuthenticationRequired");
    }

    private static async Task<string> PostUnmappedLaunchAsync(string message, CancellationToken ct)
    {
        var root = Path.Combine(Path.GetTempPath(), "c2dec24ba-srv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await using var runtime = new SessionRunnerRuntime(
            Options.Create(new Antiphon.SessionRunner.SessionRunnerSettings
            {
                SessionLogPath = root,
                PtyHostSourceDir = Path.Combine(root, "missing-host"),
                CpuWatchdogEnabled = false,
            }),
            NullLogger<SessionRunnerRuntime>.Instance);
        runtime.CreationEffectForTest = (_, _) => throw new InvalidOperationException(message);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [], EnvironmentName = "Production" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(runtime);
        var app = builder.Build();
        app.UseRunnerExceptionMapping();
        app.MapSessionLaunchRoute();
        await app.StartAsync(ct);
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()), Timeout = TimeSpan.FromSeconds(20) };
            using var reply = await http.PostAsJsonAsync("/sessions", new RunnerLaunchRequest(
                Guid.NewGuid(), "/bin/sh", [], new Dictionary<string, string>(), root, 80, 24,
                TranscriptFormat: TranscriptFormats.Grok), ct);
            var text = await reply.Content.ReadAsStringAsync(ct);
            reply.StatusCode.ShouldBe(HttpStatusCode.InternalServerError, $"launch-response-body:{text}");
            return text;
        }
        finally
        {
            await app.StopAsync();
            await app.DisposeAsync();
            try { Directory.Delete(root, recursive: true); } catch (Exception) { }
        }
    }

    private sealed class LaunchFixture : IAsyncDisposable
    {
        private readonly List<Guid> _projectIds = [];
        public required BridgeQueueHarness Harness { private get; init; }

        /// <summary>
        /// A scope of its OWN, created after the seeding below. The harness built its agent through
        /// its own scope, so that scope's DbContext still tracks the pre-launch agent row — and the
        /// ExecuteUpdate that puts the agent into the state a real Start API leaves behind bypasses
        /// the change tracker. Launching through the tracked context would read a stale Status and
        /// silently skip the rollback this suite asserts on.
        /// </summary>
        public required IServiceScope LaunchScope { private get; init; }
        public required Guid SessionId { get; init; }
        public required Guid AgentId { get; init; }
        public required string Workspace { get; init; }
        public AgentSessionRuntime Runtime => Harness.Runtime;
        public IServiceProvider Services => LaunchScope.ServiceProvider;

        public static Task<LaunchFixture> CreateAsync(params FakeAgentProtocolAdapter[] adapters) =>
            CreateAsync(new QueueAdapterFactory(adapters));

        public static Task<LaunchFixture> CreateAsync(
            IAgentProtocolAdapterFactory adapterFactory,
            Action<IServiceCollection>? extraServices = null,
            Action<DbContextOptionsBuilder>? configureDb = null)
        {
            return CreateCoreAsync(adapterFactory, extraServices, configureDb);
        }

        public static Task<LaunchFixture> CreateAsync(
            FakeAgentProtocolAdapter adapter,
            Action<IServiceCollection> extraServices) =>
            CreateCoreAsync(new QueueAdapterFactory([adapter]), extraServices, configureDb: null);

        public static Task<LaunchFixture> CreateAsync(
            FakeAgentProtocolAdapter adapter,
            Action<DbContextOptionsBuilder> configureDb) =>
            CreateCoreAsync(new QueueAdapterFactory([adapter]), extraServices: null, configureDb);

        public static Task<LaunchFixture> CreateAsync(
            FakeAgentProtocolAdapter adapter,
            Action<DbContextOptionsBuilder> configureDb,
            Action<IServiceCollection> extraServices,
            string? connectionString = null,
            TimeProvider? timeProvider = null) =>
            CreateCoreAsync(new QueueAdapterFactory([adapter]), extraServices, configureDb, connectionString, timeProvider);

        private static async Task<LaunchFixture> CreateCoreAsync(
            IAgentProtocolAdapterFactory adapterFactory,
            Action<IServiceCollection>? extraServices,
            Action<DbContextOptionsBuilder>? configureDb = null,
            string? connectionString = null,
            TimeProvider? timeProvider = null)
        {
            var harness = await ClaudeDialogFixture.CreateBridgeAsync(new BridgeQueueHarness.HarnessOptions
            {
                AlwaysOn = false,
                ConnectionString = connectionString,
                ConfigureDbContext = configureDb,
                TimeProvider = timeProvider,
                QueueClockOptIn = timeProvider is null ? null : QueueTestClock.WithoutQueueTimers(
                    "Advance the clock past the Starting generation's reconciliation grace while direct resume waits for admission."),
                ConfigureServices = s =>
                {
                    s.AddSingleton(adapterFactory);
                    s.AddSingleton<IWorktreeManager>(new StubWorktreeManager());
                    s.AddSingleton<IOptions<AgentSessionSettings>>(Options.Create(new AgentSessionSettings
                    {
                        // Everything the boot sequence waits on, compressed: these suites are about
                        // what happens when a wait FAILS, so no test should pay a real timeout.
                        FirstDeltaTimeoutMs = 200,
                        KillGraceMs = 100,
                        RemoteControlArmTimeoutMs = 300,
                        // CARD-0292 S1: resume-bridge poll. Keep this well under the arm wait so
                        // an unarmed resume falls through without a 5s production window.
                        RemoteControlResumeProbeTimeoutMs = 50,
                        // Outer budget must still fit the production 3s first-output wait plus
                        // the compressed arm wait; 800ms was clipping late-confirm tests that
                        // emit no PromptOutput and therefore sit in WaitForFirstPromptOutputAsync.
                        RemoteControlSetupTimeoutMs = 8_000,
                        SessionLogPath = Path.Combine(Path.GetTempPath(), $"antiphon-launch-fail-{Guid.NewGuid():N}"),
                    }));
                    extraServices?.Invoke(s);
                },
            });

            var workspace = Path.Combine(harness.TempRoot, "launch-workspace");
            Directory.CreateDirectory(workspace);
            var sessionId = Guid.NewGuid();
            var now = DateTime.UtcNow;
            await using (var db = harness.CreateObserverContext())
            {
                db.AgentSessions.Add(new AgentSession
                {
                    Id = sessionId,
                    CardId = null,
                    DefinitionName = "fake",
                    AgentKind = AgentKind.ClaudeCode,
                    Status = SessionStatus.Starting,
                    Cwd = workspace,
                    Cols = 120,
                    Rows = 30,
                    CreatedAt = now,
                    StartedAt = now,
                    LastSeenAt = now,
                });
                await db.SaveChangesAsync();
                // The state the Start API leaves behind before the background launch runs: the
                // agent is already Running and already points at the session being launched.
                await db.Agents.Where(a => a.Id == harness.AgentId).ExecuteUpdateAsync(u => u
                    .SetProperty(a => a.Status, AgentStatus.Running)
                    .SetProperty(a => a.PersistentSessionId, sessionId.ToString("D")));
            }

            return new LaunchFixture
            {
                Harness = harness,
                LaunchScope = harness.Provider.CreateScope(),
                SessionId = sessionId,
                AgentId = harness.AgentId,
                Workspace = workspace,
            };
        }

        public static AppDbContext CreateContext() => BridgeQueueHarness.CreateContext();

        public AppDbContext CreateObserverContext() => Harness.CreateObserverContext();

        /// <summary>
        /// One usage-bearing transcript row, which is all <c>SessionContextUsage</c> needs to
        /// compute a fullness for this session.
        /// </summary>
        public async Task SeedContextUsageAsync(int inputTokens)
        {
            await using var db = CreateContext();
            var at = DateTime.UtcNow.AddMinutes(-1);
            db.TranscriptEntries.Add(new TranscriptEntry
            {
                Id = Guid.NewGuid(),
                AgentSessionId = SessionId,
                Sequence = 1,
                Kind = TranscriptKinds.AssistantText,
                Uuid = $"fullness-{Guid.NewGuid():N}",
                Role = "assistant",
                Text = "a turn from before the restart",
                InputTokens = inputTokens,
                Timestamp = at,
                CreatedAt = at,
            });
            await db.SaveChangesAsync();
        }

        public Task LaunchInteractiveAsync(
            string? remoteControlName = null,
            bool resume = false,
            LaunchNotes? notes = null,
            // CARD-0106 S2: lets a test hand the launch a spec the resolvers never saw, which is
            // exactly the "future forgotten path" the tripwire exists for.
            AgentLaunchSpec? spec = null,
            string? initialPrompt = null,
            CancellationToken ct = default) =>
            Services.GetRequiredService<AgentSessionService>().LaunchInteractiveAsync(
                SessionId,
                AgentId,
                spec ?? LaunchSpec(Workspace),
                remoteControlName,
                resume,
                notes,
                ct,
                initialPrompt);

        /// <summary>A project/board/card graph for the card-launch path. Returns the card id.</summary>
        public async Task<Guid> CreateCardAsync(string? description = null)
        {
            var repoPath = Path.Combine(Harness.TempRoot, "repo");
            Directory.CreateDirectory(repoPath);
            var now = DateTime.UtcNow;
            var project = new Project
            {
                Id = Guid.NewGuid(),
                Name = $"Launch failure {Guid.NewGuid():N}",
                GitRepositoryUrl = "https://example.test/repo.git",
                LocalRepositoryPath = repoPath,
                BaseBranch = "main",
                CreatedAt = now,
                UpdatedAt = now,
            };
            await using (var db = CreateObserverContext())
            {
                db.Projects.Add(project);
                await db.SaveChangesAsync();
            }
            _projectIds.Add(project.Id);

            var board = await Services.GetRequiredService<BoardService>()
                .CreateAsync(new CreateBoardRequest(project.Id, "Launch failures"), CancellationToken.None);
            var card = await Services.GetRequiredService<CardService>()
                .CreateAsync(board.Id, new CreateCardRequest(null, "Leaky launch", description), CancellationToken.None);
            return card.Id;
        }

        public async Task<Guid> PrepareDirectResumeAsync()
        {
            var cardId = await CreateCardAsync();
            await using var db = CreateObserverContext();
            await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteUpdateAsync(setters => setters
                .SetProperty(s => s.CardId, cardId)
                .SetProperty(s => s.Status, SessionStatus.Stopped));
            return cardId;
        }

        public Task<AgentSessionResumeResult> ResumeDirectAsync(CancellationToken ct) =>
            Services.GetRequiredService<AgentSessionService>().ResumeAsync(SessionId,
                LaunchSpec(Workspace, AgentKind.ClaudeCode), AgentSessionResumeMode.New, ct);

        public async Task AssignAgentAsync(Guid cardId)
        {
            // Must mutate the launch-scope tracked card: CreateCardAsync loaded it on this
            // context, and StartAsync's LoadCardAsync would otherwise return the stale
            // AssignedAgentId=null instance (ExecuteUpdate on a second context does not
            // refresh tracked entities).
            var db = Services.GetRequiredService<AppDbContext>();
            var card = await db.Cards.FirstAsync(c => c.Id == cardId);
            card.AssignedAgentId = AgentId;
            await db.SaveChangesAsync();
        }

        public Task<AgentSessionStartResult> StartCardSessionAsync(
            Guid cardId,
            string prompt,
            string? remoteControlName = null,
            AgentKind kind = AgentKind.Raw,
            CancellationToken ct = default)
        {
            // Card work admission reads the runtime before sending its first prompt. Interactive
            // fixtures opt into live queue delivery separately through WireDelivery.
            if (Services.GetRequiredService<IAgentProtocolAdapterFactory>() is QueueAdapterFactory queued)
                queued.Runtime = Runtime;
            return Services.GetRequiredService<AgentSessionService>().StartAsync(
                new StartAgentSessionRequest(
                    cardId, "fake", kind, prompt, RemoteControlName: remoteControlName),
                LaunchSpec(Path.Combine(Harness.TempRoot, "repo"), kind),
                ct);
        }

        private static AgentLaunchSpec LaunchSpec(string cwd, AgentKind kind = AgentKind.Raw) =>
            new("fake", kind, "fake", [], new Dictionary<string, string>(), cwd, 120, 30);

        /// <summary>
        /// Makes the adapter reachable as this session's live terminal and models a whole delivery
        /// round trip, not just the composer half: a real Claude records the submitted prompt in its
        /// JSONL and the tailer turns it into the UserPrompt row that CARD-0055 confirms against.
        /// Needed by any test that asserts the boot's launch note / queue flush actually landed.
        /// </summary>
        public void WireDelivery(FakeAgentProtocolAdapter adapter)
        {
            adapter.RegisterOnStart = Runtime;
            adapter.OnSubmitted = async submitted =>
            {
                await InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, submitted);
                await InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
            };
        }

        /// <summary>
        /// The production attempt count these tests run at — read from the settings object rather
        /// than restated, so a change to the default cannot leave the tests asserting the old one.
        /// (The harness compresses the DELAY between attempts to zero; the count is production's.)
        /// </summary>
        public static int BootPromptAttempts => new DeliveryVerificationSettings().BootPromptAttempts;

        public Task<long> InsertTranscriptEntryAsync(
            string kind, string? text = null, string? stopReason = null, DateTime? timestamp = null) =>
            Harness.InsertTranscriptEntryAsync(kind, text, stopReason, SessionId, timestamp);

        public Task<Guid> SeedPendingMessageAsync(string body) =>
            Harness.SeedPendingMessageAsync(body, SessionId);

        public async ValueTask DisposeAsync()
        {
            foreach (var projectId in _projectIds)
                await CleanupCardGraphAsync(projectId);

            await using (var db = CreateObserverContext())
            {
                await db.SessionRuntimeActions.Where(a => a.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.SessionQueuedMessages.Where(m => m.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.TranscriptEntries.Where(t => t.AgentSessionId == SessionId).ExecuteDeleteAsync();
                await db.AgentIncidents.Where(i => i.SessionId == SessionId).ExecuteDeleteAsync();
                await db.Alerts.Where(a => a.SessionId == SessionId).ExecuteDeleteAsync();
                await db.AgentSessions.Where(s => s.Id == SessionId).ExecuteDeleteAsync();
            }

            LaunchScope.Dispose();
            await Harness.DisposeAsync();
        }

        private async Task CleanupCardGraphAsync(Guid projectId)
        {
            await using var db = CreateObserverContext();
            var boardIds = await db.Boards.Where(b => b.ProjectId == projectId).Select(b => b.Id).ToListAsync();
            var cardIds = await db.Cards.Where(c => boardIds.Contains(c.BoardId)).Select(c => c.Id).ToListAsync();
            var sessionIds = await db.AgentSessions
                .Where(s => s.CardId != null && cardIds.Contains(s.CardId.Value))
                .Select(s => s.Id)
                .ToListAsync();

            // Null the cross-links first so the deletes below aren't blocked by FK constraints.
            await db.Cards.Where(c => cardIds.Contains(c.Id)).ExecuteUpdateAsync(u => u
                .SetProperty(c => c.OwnerSessionId, (Guid?)null)
                .SetProperty(c => c.CurrentWorktreeId, (Guid?)null)
                .SetProperty(c => c.AssignedAgentId, (Guid?)null)
                .SetProperty(c => c.ActiveWorkflowRunId, (Guid?)null));
            await db.SessionQueuedMessages.Where(m => sessionIds.Contains(m.AgentSessionId)).ExecuteDeleteAsync();
            await db.TranscriptEntries.Where(t => sessionIds.Contains(t.AgentSessionId)).ExecuteDeleteAsync();
            await db.AgentIncidents.Where(i => i.SessionId != null && sessionIds.Contains(i.SessionId.Value))
                .ExecuteDeleteAsync();
            await db.Alerts.Where(a => a.SessionId != null && sessionIds.Contains(a.SessionId.Value))
                .ExecuteDeleteAsync();
            await db.RunAttempts.Where(a => cardIds.Contains(a.CardId)).ExecuteDeleteAsync();
            await db.AgentSessions.Where(s => sessionIds.Contains(s.Id)).ExecuteDeleteAsync();
            await db.Worktrees.Where(w => cardIds.Contains(w.CardId)).ExecuteDeleteAsync();
            await db.Cards.Where(c => cardIds.Contains(c.Id)).ExecuteDeleteAsync();
            await db.BoardWorkflowDefinitions.Where(d => boardIds.Contains(d.BoardId)).ExecuteDeleteAsync();
            await db.BoardColumns.Where(c => boardIds.Contains(c.BoardId)).ExecuteDeleteAsync();
            await db.Boards.Where(b => boardIds.Contains(b.Id)).ExecuteDeleteAsync();
            await db.Projects.Where(p => p.Id == projectId).ExecuteDeleteAsync();
        }
    }

    private sealed class QueueAdapterFactory(IEnumerable<IAgentProtocolAdapter> adapters) : IAgentProtocolAdapterFactory
    {
        private readonly Queue<IAgentProtocolAdapter> _adapters = new(adapters);
        public AgentSessionRuntime? Runtime { private get; set; }

        public IAgentProtocolAdapter Create(AgentKind kind)
        {
            if (!_adapters.TryDequeue(out var adapter))
                throw new InvalidOperationException("No fake adapter was queued for this launch.");
            if (adapter is FakeAgentProtocolAdapter fake && kind == AgentKind.ClaudeCode)
            {
                fake.RegisterOnStart ??= Runtime;
                return fake.WithClaudeDialogObservation();
            }
            return adapter;
        }
    }

    /// <summary>Hands the SAME adapter to every launch — how a relaunch re-touches one process.</summary>
    private sealed class SharedAdapterFactory(IAgentProtocolAdapter adapter) : IAgentProtocolAdapterFactory
    {
        public IAgentProtocolAdapter Create(AgentKind kind) =>
            adapter is FakeAgentProtocolAdapter fake && kind == AgentKind.ClaudeCode
                ? fake.WithClaudeDialogObservation() : adapter;
    }

    /// <summary>Creates the worktree directory and nothing else — no git in these tests.</summary>
    private sealed class StubWorktreeManager : IWorktreeManager
    {
        public List<string> Writes { get; } = [];

        public WorkspaceReservationKey CardWorkspace(string repoPath, string cardId) =>
            WorkspaceReservationKey.For(Path.Combine(repoPath, $"card-{cardId}"), $"feat/card-{cardId}", repoPath);

        public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
        {
            var worktreePath = CardWorkspace(repoPath, cardId).CanonicalPath;
            Writes.Add(worktreePath);
            Directory.CreateDirectory(worktreePath);
            var now = DateTimeOffset.UtcNow;
            return Task.FromResult(
                new WorktreeInfo(cardId, repoPath, worktreePath, $"feat/card-{cardId}", baseRef, now, now));
        }

        public Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<WorktreeInfo>>([]);

        public Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct) => Task.CompletedTask;

        public Task TouchAsync(string worktreePath, CancellationToken ct)
        {
            Writes.Add(worktreePath);
            return Task.CompletedTask;
        }

        public Task<int> PruneStaleAsync(CancellationToken ct) => Task.FromResult(0);
    }
}
