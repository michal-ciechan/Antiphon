using Antiphon.TestSupport;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System.Net;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.Pty;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Exceptions;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0084 S6 — the whole card in one pass, on FakeGrok: the caller's <c>--kind Grok</c> choice
/// travels from the delegate command (<c>scripts/antiphon delegate create</c>) through task creation, dispatch, a REAL launched
/// process, brief delivery, turn settlement and pricing, and every one of those stages is the
/// production object, not a stand-in for it.
///
/// <para>S1-S5 each proved their own seam and stopped at its edge: S1 drove the spill gate through a
/// pty but built the brief by hand, S3 asserted the launch ARGUMENTS a dispatch composes but
/// deliberately spawned nothing, and S5 priced a settle whose transcript rows were seeded. The
/// failure this test exists to catch is the one none of them can see — a seam that is correct on
/// both sides and wrong in the middle. A kind that reaches the task row but not the session row, a
/// spec that names grok.exe while the pool hands back a warm Claude, a brief that spills to a file
/// the launched process never hears about, a settlement that reads the right rows and prices them
/// off the wrong ladder.</para>
///
/// <para><b>What is real here.</b> The command is the real <c>DelegateCli</c>, in process, over real HTTP; the
/// request it posts is deserialized and handed to the real <see cref="AgentTaskService"/>; the
/// dispatch is <see cref="AgentTaskDispatcher.TickAsync"/>; the launch goes through
/// <see cref="AgentSessionLaunchQueue"/> into <see cref="AgentSessionService"/> and really starts
/// fakegrok.exe on a real ConPTY; the brief travels the <see cref="SessionMessageQueueService"/>
/// delivery path; the transcript is read by the real <c>GrokTranscriptTailer</c> and
/// <c>GrokTranscriptNormalizer</c> inside the runner; and settlement fires by itself, the way
/// production fires it, out of <see cref="AgentSessionRuntime.SyncTranscriptAsync"/>.</para>
///
/// <para><b>What is not.</b> Two seams, both named where they are used. The API ENDPOINT is a
/// three-line relay (<see cref="DelegateTaskApiRelay"/>) rather than the mapped route — everything
/// from the request DTO inward is the shipped code, and the route's only other job, caller
/// resolution, is mirrored exactly. And <see cref="SessionRunnerEventPump"/> — the hosted service
/// that feeds runner events to the server — is replaced by a loop over the runtime's own
/// <c>SyncTranscriptAsync</c>, which is the same persistence path that service's reconnect
/// catch-up takes.</para>
/// </summary>
[Category("Integration")]
[NotInParallel(["Headed", "AgentQueue"])]
[ParallelLimiter<ProcessSpawnLimit>]
public class GrokDelegateEndToEndTests
{
    private static bool IsWindows => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    private static string FakeGrokExe =>
        TestHelperOutput.PathOf("Antiphon.FakeGrok", "fakegrok.exe");

    private static string FakeClaudeExe =>
        TestHelperOutput.PathOf("Antiphon.FakeClaude", "fakeclaude.exe");

    /// <summary>
    /// The backend this deployment runs, and the one that makes the test mean something: on the
    /// inbox conhost every brief already spills at 900 bytes, so "the Grok brief spilled" would pass
    /// with S1 reverted. The modern ceiling is 43 200 bytes — room to type this whole brief — so the
    /// spill can only come from the kind.
    /// </summary>
    private const string ModernBackend = "modern";

    /// <summary>
    /// A brief whose meaning lives in its line breaks: a command, a path, and a tail marker that a
    /// composer joining every line would fuse into the following word.
    /// </summary>
    private const string MultilineGoal =
        "HEAD-MARKER prove the Grok delegate path end to end.\n"
        + "run: dotnet run --project tests/Antiphon.Tests --treenode-filter \"/*/*/GrokDelegateEndToEndTests/*\"\n"
        + "read: docs/superpowers/plans/2026-08-18-grok-delegate-kind-card-0084.md\n"
        + "MIDDLE-MARKER Report what the launched process actually received.\n"
        + "TAIL-MARKER";

    // ---- the capstone --------------------------------------------------------------------------

    [Test]
    public async Task a_Kind_Grok_worker_with_unsafe_registry_rules_is_refused_before_any_process_starts()
    {
        if (!IsWindows) throw new SkipTestException("Windows raw-argv policy test");
        using var workspace = new TempWorkspace();
        var home = Path.Combine(workspace.Path, "unused-grok-home");
        var sentinel = "private-raw-" + Guid.NewGuid().ToString("N");
        await using var harness = BuildHarness(workspace.Path, home, "grok-must-never-start.exe",
            grokArgs: ["--rules", "first line\n" + sentinel]);
        using var relay = new DelegateTaskApiRelay(workspace.Path, harness.Delegation);
        var title = "unsafe-raw-" + Guid.NewGuid().ToString("N");
        var run = await DelegateScriptRunner.RunAsync(relay.BaseUrl,
            "create", "--role", "Code", "--shared", "--kind", "Grok", "--title", title, "--goal", MultilineGoal, "--dir", workspace.Path);
        run.ExitCode.ShouldBe(0, run.Output);
        using (var scope = harness.Provider.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);
        await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromSeconds(15), CancellationToken.None);
        await using var db = CreateContext();
        var task = await db.AgentTasks.SingleAsync(t => t.Title == title && t.WorkingDirectory == workspace.Path);
        task.AgentKind.ShouldBe(AgentKind.Grok); task.Status.ShouldBe(AgentTaskStatus.Failed);
        task.FailureReason.ShouldNotBeNull().ShouldNotContain(sentinel);
        (await harness.Runner.ListAsync(CancellationToken.None)).ShouldBeEmpty();
        var refused = await db.AgentSessions.SingleAsync(s => s.Id == task.AgentSessionId);
        refused.Status.ShouldBe(SessionStatus.Failed);
        refused.FailureReason.ShouldNotBeNull().ShouldContain("grok_rules_argv_unsafe");
        (await db.SessionQueuedMessages.CountAsync(m => m.AgentSessionId == refused.Id)).ShouldBe(0);
    }

    [Test]
    public async Task a_Kind_Grok_worker_dispatched_from_the_delegate_script_reads_rules_settles_and_prices_on_the_grok_ladder()
    {
        if (!IsWindows) throw new SkipTestException("ConPTY only on Windows");
        if (!File.Exists(FakeGrokExe))
            throw new SkipTestException($"fakegrok.exe not staged at {FakeGrokExe} — build the solution first");

        using var workspace = new TempWorkspace();
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-grok-home-{Guid.NewGuid():N}");
        await using var harness = BuildHarness(workspace.Path, grokHome, grokExe: FakeGrokExe, configure: d =>
            // fakegrok's agent_message_chunk carries no promptId (its own contract comment, and
            // GrokTranscriptNormalizer's, both say so) while REAL grok's does — so the AssistantText
            // it produces cannot share the TurnEnd's ApiCallId, and CARD-0046's identity gate would
            // hold every settlement here for the full grace before settling it as
            // "final message never arrived". That is a property of the fake's metadata, not of the
            // delegation path this test is about, so it takes the documented escape hatch: at 0 the
            // settle behaves exactly as it did before CARD-0046, report included.
            d.FinalMessageGraceSeconds = 0);

        // The ceilings the whole test hangs on. If the modern backend were unavailable and the
        // profile had fallen back, "it spilled" would stop being evidence of anything.
        harness.Provider.GetRequiredService<PtyDeliveryProfile>().Ceilings.Backend
            .ShouldBe(DeliveryBackend.ModernConPty, "the spill assertions below are only meaningful on the raised ceilings");

        Guid sessionId = Guid.Empty;
        try
        {
            // ---- 1. the caller's choice, made the way an agent makes it ----------------------
            using var relay = new DelegateTaskApiRelay(workspace.Path, harness.Delegation);
            var run = await DelegateScriptRunner.RunAsync(
                relay.BaseUrl,
                "create", "--role", "Code", "--shared", "--kind", "Grok", "--title", "CARD-0084 S6", "--goal", MultilineGoal,
                "--dir", workspace.Path);

            run.ExitCode.ShouldBe(0, $"{run.Output}\n{relay.LastFailure}");
            run.Output.ShouldContain("[Grok]", customMessage:
                "the script echoes the RESOLVED kind — a caller who asked for Grok must be told they got it");

            await using var created = CreateContext();
            var queued = await created.AgentTasks.AsNoTracking()
                .SingleAsync(t => t.Title == "CARD-0084 S6" && t.WorkingDirectory == workspace.Path);
            queued.AgentKind.ShouldBe(AgentKind.Grok, "the choice reached the stored row");
            queued.ModelLevel.ShouldBe(AgentModelLevel.Frontier, "the Code role's tier, unchanged by the kind");
            queued.Status.ShouldBe(AgentTaskStatus.Queued);
            queued.Goal.ShouldContain("\n", customMessage:
                "the brief must really be multi-line or the spill proves nothing");

            // ---- 2. dispatch, and the launch it queues ---------------------------------------
            using (var scope = harness.Provider.CreateScope())
            {
                var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
                await dispatcher.TickAsync(CancellationToken.None);
            }

            await using (var afterTick = CreateContext())
            {
                var dispatched = await afterTick.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
                dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched, dispatched.FailureReason ?? "no failure reason");
                sessionId = dispatched.AgentSessionId.ShouldNotBeNull();
            }
            using var pump = new CancellationTokenSource();
            var pumping = PumpTranscriptAsync(harness.Provider, sessionId, pump.Token);
            try
            {
                await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromMinutes(2), CancellationToken.None);
                await WaitUntilAsync(async () =>
                {
                    await using var db = CreateContext();
                    return await db.AgentTasks.AnyAsync(t => t.Id == queued.Id && t.Status == AgentTaskStatus.Succeeded);
                }, TimeSpan.FromSeconds(60), async () => await ScreenAsync(harness, sessionId));
                await using var db = CreateContext();
                var task = await db.AgentTasks.SingleAsync(t => t.Id == queued.Id);
                task.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
                task.AgentKind.ShouldBe(AgentKind.Grok);
                var rules = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId && m.RulesRefreshKey != null);
                rules.RulesAcknowledgedAt.ShouldNotBeNull();
                var brief = await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == sessionId && m.RulesRefreshKey == null);
                brief.CreatedAt.ShouldBeGreaterThanOrEqualTo(rules.RulesAcknowledgedAt!.Value);
                var spec = harness.Runner.SpecFor(sessionId).ShouldNotBeNull();
                spec.GrokRulesPayload.ShouldNotBeNull().Content.ShouldContain("[bundle:");
                spec.Args.ShouldNotContain("--rules");
                var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
                var receipt = GrokRulesRefreshService.Receipt(session).ShouldNotBeNull();
                (await File.ReadAllTextAsync(receipt.Path)).ShouldBe(spec.GrokRulesPayload.Content);
                var native = await LiveFixtureText.ReadWithRetryAsync(SessionFile(grokHome, workspace.Path, sessionId, "updates.jsonl"));
                native.ShouldContain("read_file");
                var spillName = $"task-{DelegationReportFormatter.Short(task.Id)}-brief.md";
                var spilled = await File.ReadAllTextAsync(Path.Combine(workspace.Path, ".antiphon", spillName));
                foreach (var marker in new[] { "HEAD-MARKER", "MIDDLE-MARKER", "TAIL-MARKER" }) spilled.ShouldContain(marker);
                native.ShouldContain(spillName); // FakeGrok confirms the pointer; native full-read evidence is V-8.
                var spend = new TokenSpend(task.TokensIn, task.CacheReadTokens, task.CacheCreationTokens, task.TokensOut);
                task.CostUsd.ShouldBe(DelegationCost.Estimate(harness.Delegation.Pricing, task.ModelLevel, spend,
                    task.CompletedAt!.Value, AgentKind.Grok));
            }
            finally { pump.Cancel(); await pumping; }
        }
        finally
        {
            await CleanupAsync(harness, sessionId, workspace.Path, grokHome);
        }
    }

    /// <summary>
    /// CARD-0329: the unmarked two-turn nudge contract on the same real path as the
    /// CARD-0243 capstone. Fakegrok answers the brief without a closing line; the
    /// WhenIdle nudge is delivered; a controlled after-Enter transport cut makes its real reply
    /// precede late confirmation of the nudge. Settlement must
    /// accept a reply whose <c>TurnEnd.CreatedAt</c> landed after enqueue but before
    /// the nudge row's <c>SentAt</c> (the confirmation/tailer race).
    /// </summary>
    [Test]
    public async Task an_unmarked_grok_reply_inside_one_tailer_poll_of_the_nudge_settles_unmarked_after_nudge()
    {
        if (!IsWindows) throw new SkipTestException("ConPTY only on Windows");
        if (!File.Exists(FakeGrokExe))
            throw new SkipTestException($"fakegrok.exe not staged at {FakeGrokExe} — build the solution first");

        using var workspace = new TempWorkspace();
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-nudge-home-{Guid.NewGuid():N}");
        await using var harness = BuildHarness(
            workspace.Path, grokHome, grokExe: FakeGrokExe, fakeReportLine: false,
            configure: d => d.FinalMessageGraceSeconds = 0);
        var nudgeCut = 0;
        harness.Runner.AfterInputAsync = async (id, input, ct) =>
        {
            if (input != "\r" || Volatile.Read(ref nudgeCut) != 0) return;
            await using var db = CreateContext();
            var nudge = await db.SessionQueuedMessages.AsNoTracking().FirstOrDefaultAsync(m =>
                m.AgentSessionId == id && m.DeliveryVerdict == null
                && m.Body.Contains("Your turn ended without the closing report line"), ct);
            if (nudge is null) return;
            // The first SentAt is a pre-write claim. Lose the acknowledgement after the real
            // reply, then let the normal late-confirm path stamp SentAt from that receipt.
            await WaitUntilAsync(async () =>
            {
                await using var read = CreateContext();
                var prompt = await read.TranscriptEntries.AsNoTracking()
                    .Where(t => t.AgentSessionId == id && t.Kind == TranscriptKinds.UserPrompt
                        && t.Sequence > (nudge.LastDeliveryBaselineSequence ?? 0)
                        && t.Text == nudge.Body).OrderByDescending(t => t.Sequence).FirstOrDefaultAsync(ct);
                return prompt is not null && await read.TranscriptEntries.AnyAsync(t =>
                    t.AgentSessionId == id && t.Kind == TranscriptKinds.TurnEnd && t.Sequence > prompt.Sequence, ct);
            }, TimeSpan.FromSeconds(20), () => ScreenAsync(harness, id));
            Interlocked.Exchange(ref nudgeCut, 1);
            throw new IOException("Owned nudge cut after recipient reply, before queue confirmation");
        };

        Guid sessionId = Guid.Empty;
        using var pump = new CancellationTokenSource();
        Task? pumping = null;
        try
        {
            using var relay = new DelegateTaskApiRelay(workspace.Path, harness.Delegation);
            var run = await DelegateScriptRunner.RunAsync(
                relay.BaseUrl,
                "create", "--role", "Code", "--shared", "--kind", "Grok", "--title", "CARD-0329 unmarked nudge", "--goal", MultilineGoal, "--dir", workspace.Path);

            run.ExitCode.ShouldBe(0, $"{run.Output}\n{relay.LastFailure}");

            await using var created = CreateContext();
            var queued = await created.AgentTasks.AsNoTracking()
                .SingleAsync(t => t.Title == "CARD-0329 unmarked nudge" && t.WorkingDirectory == workspace.Path);

            using (var scope = harness.Provider.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);

            await using (var afterTick = CreateContext())
            {
                var dispatched = await afterTick.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
                dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched, dispatched.FailureReason ?? "no failure reason");
                sessionId = dispatched.AgentSessionId.ShouldNotBeNull();
            }

            pumping = PumpTranscriptAsync(harness.Provider, sessionId, pump.Token);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromMinutes(2), CancellationToken.None);

            var spillName = $"task-{DelegationReportFormatter.Short(queued.Id)}-brief.md";
            var spill = Path.Combine(workspace.Path, ".antiphon", spillName);
            File.Exists(spill).ShouldBeTrue($"a Grok brief must travel by file — expected {spill}");

            await using (var delivered = CreateContext())
            {
                var brief = await delivered.SessionQueuedMessages.AsNoTracking()
                    .SingleAsync(m => m.AgentSessionId == sessionId && m.Body.Contains(spillName));
                brief.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
                brief.Status.ShouldBe(QueuedMessageStatus.Sent, await ScreenAsync(harness, sessionId));
            }

            await WaitUntilAsync(
                async () =>
                {
                    if (Volatile.Read(ref nudgeCut) == 1)
                        await harness.Provider.GetRequiredService<SessionMessageQueueService>()
                            .FlushSessionAsync(sessionId, CancellationToken.None);
                    await using var db = CreateContext();
                    var stored = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
                    return stored.Status != AgentTaskStatus.Dispatched;
                },
                TimeSpan.FromSeconds(60),
                async () => await DescribeUnmarkedNudgeTimeoutAsync(queued.Id, sessionId, harness));

            pump.Cancel();
            await pumping;
            Volatile.Read(ref nudgeCut).ShouldBe(1, "the receipt-before-confirmation ordering must be forced");

            await using var verify = CreateContext();
            var settled = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
            settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
            settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.UnmarkedAfterNudge);
            settled.Result.ShouldNotBeNull();
            settled.Result.ShouldContain("FAKE response to:");
            settled.Result.ShouldContain("Your turn ended without", customMessage:
                "the report is the second (nudge) turn, whose echo is truncated to 60 chars");
            settled.Result.ShouldNotContain("role=Code", customMessage:
                "the first unmarked brief turn must not be the settled report");

            settled.ReportNudgedSequence.ShouldNotBeNull();
            settled.ReportNudgeMessageId.ShouldNotBeNull();
            var nudge = await verify.SessionQueuedMessages.AsNoTracking()
                .SingleAsync(m => m.Id == settled.ReportNudgeMessageId);
            nudge.Origin.ShouldBe(QueuedMessageOrigin.Delegation);
            nudge.Body.ShouldContain("Your turn ended without the closing report line");
            nudge.SentAt.ShouldNotBeNull();
            nudge.DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);

            var replyEnd = await verify.TranscriptEntries.AsNoTracking()
                .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd)
                .OrderByDescending(t => t.Sequence)
                .FirstAsync();
            replyEnd.Sequence.ShouldBeGreaterThan(settled.ReportNudgedSequence.Value);
            (nudge.CreatedAt < replyEnd.CreatedAt).ShouldBeTrue(
                $"nudge.CreatedAt={nudge.CreatedAt:o} boundary.CreatedAt={replyEnd.CreatedAt:o} "
                + $"nudge.SentAt={nudge.SentAt:o} seq={replyEnd.Sequence} "
                + $"nudgedSeq={settled.ReportNudgedSequence} task={DelegationReportFormatter.Short(settled.Id)}");
            (replyEnd.CreatedAt <= nudge.SentAt).ShouldBeTrue(
                $"nudge.CreatedAt={nudge.CreatedAt:o} boundary.CreatedAt={replyEnd.CreatedAt:o} "
                + $"nudge.SentAt={nudge.SentAt:o} seq={replyEnd.Sequence} "
                + $"nudgedSeq={settled.ReportNudgedSequence} task={DelegationReportFormatter.Short(settled.Id)}");
        }
        finally
        {
            pump.Cancel();
            if (pumping is not null) await pumping;
            await CleanupAsync(harness, sessionId, workspace.Path, grokHome);
        }
    }

    // ---- CARD-0353 S4 / CARD-0312 P1: the boot turn the provider never answers -------------------

    /// <summary>
    /// The measured 2026-09-03 incident, end to end on a real pty: an xAI capacity window left
    /// three Grok requests accepted and never answered — no first token, no retry, no error,
    /// because Grok Build 1.0.13 has no first-token timeout. The transcript ends at the delegate's
    /// own pointer prompt and the screen sits on "Waiting for response…".
    ///
    /// <para>CARD-1151 (Q-1 option B) makes this detection until an explicit retry. The sweep
    /// records one <c>BootStallDetected</c> warning and leaves the task Dispatched on attempt 1
    /// with the same session, a null failure and an empty stopper. It does not kill or requeue.
    /// An explicit <c>RetryAsync</c> is the only retry; this witness does not drive one, because
    /// a live ConPTY session keeps the ephemeral slug and the next insert collides on
    /// <c>IX_Agents_Slug</c> (CARD-0870). That requeue is unchanged. Linux skips: ConPTY only.</para>
    ///
    /// <para>Everything the harness above makes real is real here too: the script, the dispatch,
    /// the launch onto a ConPTY, the delivery path, the runner's own tailer. The one thing that is
    /// arranged is WHICH turn hangs — <c>ANTIPHON_FAKE_NO_TASK_REPLY</c> on the task's launch-env
    /// override, so the rules ack is stored and the task brief is never answered.</para>
    ///
    /// <para>The double-jeopardy control matters as much as the positive one: the delivery watchdog
    /// fires on <c>started == false</c> and the boot arm on <c>started == true</c>, so they are
    /// mutually exclusive by construction — and this asserts it against the same task rather than
    /// by reading the two predicates.</para>
    /// </summary>
    // CARD-1151: boot silence is detection. The sweep does not fail, kill, or retry.
    [Test]
    public async Task a_provider_that_never_answers_boot_is_detected_until_explicit_retry()
    {
        if (!IsWindows) throw new SkipTestException("ConPTY only on Windows");
        if (!File.Exists(FakeGrokExe))
            throw new SkipTestException($"fakegrok.exe not staged at {FakeGrokExe} — build the solution first");

        using var workspace = new TempWorkspace();
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-stall-home-{Guid.NewGuid():N}");
        await using var harness = BuildHarness(workspace.Path, grokHome, grokExe: FakeGrokExe, configure: d =>
        {
            d.FinalMessageGraceSeconds = 0;
            // Armed at the shipped default; the elapsed time is arranged by back-dating the rows
            // below rather than by loosening the deadline, so this test cannot pass because the
            // number was made generous.
            d.BootModelWaitDeadlineMinutes = 8;
            // The repeat hold is a different slice. Leave it disarmed so it cannot mask detection.
            d.BootStallRepeatHoldMinutes = 0;
        });

        Guid sessionId = Guid.Empty;
        try
        {
            using var relay = new DelegateTaskApiRelay(workspace.Path, harness.Delegation);
            var run = await DelegateScriptRunner.RunAsync(
                relay.BaseUrl,
                "create", "--role", "Code", "--shared", "--kind", "Grok", "--title", "CARD-0353 boot stall", "--goal", MultilineGoal, "--dir", workspace.Path);
            run.ExitCode.ShouldBe(0, $"{run.Output}\n{relay.LastFailure}");

            Guid taskId;
            await using (var created = CreateContext())
            {
                var queued = await created.AgentTasks
                    .SingleAsync(t => t.Title == "CARD-0353 boot stall" && t.WorkingDirectory == workspace.Path);
                taskId = queued.Id;
                // The provider incident, armed on THIS attempt only.
                queued.LaunchEnvOverrideJson = "{\"ANTIPHON_FAKE_NO_TASK_REPLY\":\"1\"}";
                await created.SaveChangesAsync();
            }

            using (var scope = harness.Provider.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);

            await using (var afterTick = CreateContext())
            {
                var dispatched = await afterTick.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
                dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched, dispatched.FailureReason ?? "no failure reason");
                sessionId = dispatched.AgentSessionId.ShouldNotBeNull();
            }

            using var pump = new CancellationTokenSource();
            var pumping = PumpTranscriptAsync(harness.Provider, sessionId, pump.Token);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromMinutes(2), CancellationToken.None);

            // ---- the delivery SUCCEEDED; only the answer is missing --------------------------
            await WaitUntilAsync(
                async () =>
                {
                    await using var db = CreateContext();
                    return await db.TranscriptEntries.CountAsync(t =>
                        t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt
                        && t.Text != null && !t.Text.StartsWith("[antiphon-grok-rules:")) > 0;
                },
                TimeSpan.FromSeconds(60),
                async () => $"the pointer prompt never reached the transcript. Screen:\n{await ScreenAsync(harness, sessionId)}");

            var spill = Path.Combine(
                workspace.Path, ".antiphon", $"task-{DelegationReportFormatter.Short(taskId)}-brief.md");
            File.Exists(spill).ShouldBeTrue("the brief spilled, as every non-Claude brief does");

            await using (var db = CreateContext())
            {
                var prompt = await db.TranscriptEntries.AsNoTracking()
                    .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.UserPrompt
                        && t.Text != null && !t.Text.StartsWith("[antiphon-grok-rules:"))
                    .OrderBy(t => t.Sequence)
                    .FirstAsync();
                (prompt.Text ?? "").ShouldContain(
                    $"task-{DelegationReportFormatter.Short(taskId)}-brief.md",
                    customMessage: "delivery is NOT the problem — the pointer is in the transcript");

                (await db.TranscriptEntries.AnyAsync(t =>
                    t.AgentSessionId == sessionId
                    && t.Sequence > prompt.Sequence
                    && (t.Kind == TranscriptKinds.AssistantText
                        || t.Kind == TranscriptKinds.Thinking
                        || t.Kind == TranscriptKinds.ToolCall
                        || t.Kind == TranscriptKinds.TurnEnd)))
                    .ShouldBeFalse("the model produced nothing at all — this is the stall");

                (await db.SessionQueuedMessages.AsNoTracking()
                    .SingleAsync(m => m.AgentSessionId == sessionId && m.RulesRefreshKey == null))
                    .Status.ShouldBe(QueuedMessageStatus.Sent);
            }

            pump.Cancel();
            await pumping;

            // Twelve minutes is past the eight-minute boot notice and short of the twenty-minute
            // operator threshold, so the sweep records BootStallDetected and not NeedsOperator.
            await BackdateAsync(sessionId, taskId, minutes: 12);

            // ---- what a check-in would have SAID about it ------------------------------------
            using (var scope = harness.Provider.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var probe = new DelegateCheckProbe(
                    new DelegateCheckProbeStore(db),
                    scope.ServiceProvider.GetRequiredService<GitWorkspaceService>(),
                    TimeProvider.System,
                    Options.Create(new SupervisionSettings()),
                    Options.Create(harness.Delegation));
                var facts = await probe.GatherAsync(
                    await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId),
                    CancellationToken.None);
                var digest = DelegateCheckProbe.RenderDigest(facts);
                digest.ShouldContain("BOOT TURN", customMessage:
                    "the fact the interpreter lacked on 2026-09-03, when it read this exact shape "
                    + "as 'brief delivery failed' twice");
                digest.ShouldContain("DEADLINE: PAST BootModelWait");
            }

            // ---- the double-jeopardy control -------------------------------------------------
            using (var scope = harness.Provider.CreateScope())
            {
                var dispatcher = scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>();
                (await dispatcher.FailNeverStartedAsync(CancellationToken.None)).ShouldBe(0, customMessage:
                    "the delivery watchdog fires on started == false; this task's prompt landed");
                (await CreateContext().AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId))
                    .Status.ShouldBe(AgentTaskStatus.Dispatched);
            }

            // ---- the boot arm: detection twice, still the same attempt ----------------------
            for (var pass = 0; pass < 2; pass++)
            {
                using var scope = harness.Provider.CreateScope();
                await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>()
                    .FailOverdueTasksAsync(CancellationToken.None);
            }

            await using (var afterSweep = CreateContext())
            {
                var detected = await afterSweep.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
                detected.Status.ShouldBe(AgentTaskStatus.Dispatched);
                detected.AgentSessionId.ShouldBe(sessionId);
                detected.Attempt.ShouldBe(1);
                detected.FailureCode.ShouldBeNull();
                detected.FailureReason.ShouldBeNull();
                (await afterSweep.AgentIncidents.AnyAsync(
                    i => i.SessionId == sessionId && i.Kind == AgentIncidentKind.ProviderUnresponsive))
                    .ShouldBeFalse();
                var warnings = await afterSweep.AgentTaskEvents.AsNoTracking()
                    .Where(e => e.AgentTaskId == taskId && e.Type == AgentTaskEventType.Warning
                        && e.Detail.StartsWith("BootStall"))
                    .Select(e => e.Detail)
                    .ToListAsync();
                warnings.Count.ShouldBe(1, string.Join(" | ", warnings));
                warnings[0].ShouldStartWith(BootStallPolicy.DetectedToken + " ");
                (await afterSweep.AgentTaskEvents.AnyAsync(e => e.AgentTaskId == taskId
                    && (e.Type == AgentTaskEventType.Failed || e.Type == AgentTaskEventType.Retried)))
                    .ShouldBeFalse();
            }

            harness.Provider.GetRequiredService<IDelegateSessionStopper>()
                .ShouldBeOfType<RecordingSessionStopper>()
                .Killed.ShouldBeEmpty();
        }
        finally
        {
            await CleanupAsync(harness, sessionId, workspace.Path, grokHome);
        }
    }

    /// <summary>
    /// Move this session's transcript rows and its task's dispatch back in time, so the deadline
    /// policy reads the elapsed time a real stall would have accumulated. The rows themselves are
    /// what the policy reads; nothing about the mechanism is stubbed.
    /// </summary>
    private static async Task BackdateAsync(Guid sessionId, Guid taskId, int minutes)
    {
        var shift = TimeSpan.FromMinutes(minutes);
        await using var db = CreateContext();
        foreach (var row in await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).ToListAsync())
        {
            row.Timestamp = (row.Timestamp ?? row.CreatedAt) - shift;
            row.CreatedAt -= shift;
        }

        var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
        session.StartedAt -= shift;
        session.CreatedAt -= shift;

        var task = await db.AgentTasks.SingleAsync(t => t.Id == taskId);
        task.DispatchedAt = (task.DispatchedAt ?? DateTime.UtcNow) - shift;
        task.CreatedAt -= shift;
        await db.SaveChangesAsync();
    }

    // ---- the Claude control --------------------------------------------------------------------

    /// <summary>
    /// The same journey with the flag omitted, which is what every existing caller does. Its value
    /// is entirely in being run through the SAME harness: a kind branch that broke Claude's launch,
    /// its inline brief or its price would show up here and nowhere else in this file.
    ///
    /// <para>Its turn is SEEDED rather than driven through fakeclaude, and deliberately: the Claude
    /// transcript tailer follows <c>~/.claude/projects</c> of the machine running the tests, so a
    /// runner-tailed Claude session would read a stranger's conversation (CARD-0006). The launch is
    /// real; the rows the settle path reads are the measured Claude shape, seeded the way
    /// <see cref="AgentTaskReplyIntegrationTests"/> seeds them, and carry the same one-in/one-out
    /// counters as the Grok run above so the two prices are directly comparable.</para>
    /// </summary>
    [Test]
    public async Task a_ClaudeCode_worker_still_launches_claude_types_its_brief_inline_and_prices_on_the_claude_ladder()
    {
        if (!IsWindows) throw new SkipTestException("ConPTY only on Windows");
        if (!File.Exists(FakeClaudeExe))
            throw new SkipTestException($"fakeclaude.exe not staged at {FakeClaudeExe} — build the solution first");

        using var workspace = new TempWorkspace();
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-claude-home-{Guid.NewGuid():N}");
        await using var harness = BuildHarness(
            workspace.Path, grokHome, grokExe: FakeGrokExe, claudeExe: FakeClaudeExe);

        Guid sessionId = Guid.Empty;
        try
        {
            using var relay = new DelegateTaskApiRelay(workspace.Path, harness.Delegation);
            var run = await DelegateScriptRunner.RunAsync(
                relay.BaseUrl, "create", "--role", "Code", "--shared", "--title", "CARD-0084 S6 control", "--goal", MultilineGoal,
                "--dir", workspace.Path);

            run.ExitCode.ShouldBe(0, $"{run.Output}\n{relay.LastFailure}");
            run.Output.ShouldContain("queued task");
            run.Output.ShouldNotContain("[ClaudeCode]", customMessage: "the default kind is not news to the caller");
            run.Output.ShouldNotContain("[Grok]");

            await using var created = CreateContext();
            var queued = await created.AgentTasks.AsNoTracking()
                .SingleAsync(t => t.Title == "CARD-0084 S6 control" && t.WorkingDirectory == workspace.Path);
            queued.AgentKind.ShouldBe(AgentKind.ClaudeCode, "an omitted -Kind resolves exactly as before");

            using (var scope = harness.Provider.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);

            await using (var afterTick = CreateContext())
            {
                var dispatched = await afterTick.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
                dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched, dispatched.FailureReason ?? "no failure reason");
                sessionId = dispatched.AgentSessionId.ShouldNotBeNull();
            }

            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromMinutes(2), CancellationToken.None);

            var spec = harness.Runner.SpecFor(sessionId).ShouldNotBeNull();
            var args = spec.Args.ToList();
            spec.DefinitionName.ShouldBe("claude");
            spec.Kind.ShouldBe(AgentKind.ClaudeCode);
            var name = args.IndexOf("--name");
            name.ShouldBeGreaterThanOrEqualTo(0, "--name is how a Claude delegate is identified on its command line");
            args[name + 1].ShouldBe($"task-{DelegationReportFormatter.Short(queued.Id)}");
            args[args.IndexOf("--model") + 1].ShouldBe("fable", "Frontier on Claude");
            args.ShouldContain("--append-system-prompt");
            args.ShouldNotContain("--rules", customMessage: "--rules is Grok's channel and Claude has no such flag");

            await using (var live = CreateContext())
            {
                var session = await live.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
                session.AgentKind.ShouldBe(AgentKind.ClaudeCode);
                session.DefinitionName.ShouldBe("claude");
            }

            // The contrast S1 exists for, on the SAME backend and the same brief: Claude's composer
            // keeps the line breaks, so the whole brief is typed and no file is written.
            var spill = Path.Combine(
                workspace.Path, ".antiphon", $"task-{DelegationReportFormatter.Short(queued.Id)}-brief.md");
            File.Exists(spill).ShouldBeFalse("a Claude brief of this size is typed inline; nothing spills");

            string body;
            await using (var delivered = CreateContext())
            {
                var message = await delivered.SessionQueuedMessages.AsNoTracking()
                    .SingleAsync(m => m.AgentSessionId == sessionId);
                body = message.Body;
                body.ShouldContain("TAIL-MARKER", customMessage: "the whole brief was typed, not a pointer to it");
                body.ShouldContain("\n", customMessage: "and it kept its line breaks");
            }

            // Settlement over the measured Claude turn shape: the report and the boundary share an
            // ApiCallId, so this side takes CARD-0046's normal Landed path with the shipped grace.
            var apiCallId = $"msg_{Guid.NewGuid():N}";
            await SeedEntryAsync(sessionId, TranscriptKinds.UserPrompt, body, null);
            await SeedEntryAsync(
                sessionId,
                TranscriptKinds.AssistantText,
                "Done. 3 passed, 0 failed.\n" + DelegationReportFormatter.ReportToken(queued.Id, "done"),
                apiCallId);
            await SeedEntryAsync(sessionId, TranscriptKinds.TurnEnd, null, apiCallId, inputTokens: 1, outputTokens: 1);

            await harness.Provider.GetRequiredService<AgentTaskReplyService>()
                .OnTurnEndAsync(sessionId, CancellationToken.None);

            await using var verify = CreateContext();
            var settled = await verify.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
            settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
            settled.Result.ShouldNotBeNull().ShouldContain("3 passed", customMessage:
                "the report is the seeded turn-ending text");
            settled.ReportEvidence.ShouldBe(AgentTaskReportEvidence.Marked);
            settled.TokensIn.ShouldBe(1);
            settled.TokensOut.ShouldBe(1);

            var spend = new TokenSpend(
                settled.TokensIn, settled.CacheReadTokens, settled.CacheCreationTokens, settled.TokensOut);
            var pricing = harness.Delegation.Pricing;
            settled.CostUsd.ShouldBe(
                DelegationCost.Estimate(pricing, settled.ModelLevel, spend, settled.CompletedAt!.Value),
                "the kind-free figure — the overlay must not move a Claude row by a cent");
            settled.CostUsd.ShouldBe(0.000060m);
            settled.CostUsd.ShouldBeGreaterThan(
                DelegationCost.Estimate(pricing, settled.ModelLevel, spend, settled.CompletedAt!.Value, AgentKind.Grok),
                "the same tokens on the same tier cost more on Claude's ladder — which is the whole point of S5");
        }
        finally
        {
            await CleanupAsync(harness, sessionId, workspace.Path, grokHome);
        }
    }

    /// <summary>
    /// CARD-0491 V-5. One conditional Ctrl+C reaches FakeGrok through the real runner.
    /// The cancelled boundary flushes the refinement; a complete UserPrompt confirms it;
    /// FakeGrok's later report settles the open delegate. The task row stays
    /// <see cref="AgentTaskStatus.Dispatched"/> until that report (dispatch does not write
    /// <see cref="AgentTaskStatus.Working"/>).
    /// </summary>
    [Test]
    public async Task a_mid_turn_interrupt_refinement_reaches_a_working_fakegrok_delegate_as_a_complete_UserPrompt()
    {
        if (!IsWindows) throw new SkipTestException("ConPTY only on Windows");
        if (!File.Exists(FakeGrokExe))
            throw new SkipTestException($"fakegrok.exe not staged at {FakeGrokExe} — build the solution first");

        using var workspace = new TempWorkspace();
        var grokHome = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-c0491-{Guid.NewGuid():N}");
        var holdPath = Path.Combine(workspace.Path, "report-hold");
        var inputLog = Path.Combine(workspace.Path, "fakegrok-input.log");
        var env = new Dictionary<string, string>
        {
            ["GROK_HOME"] = grokHome,
            ["ANTIPHON_FAKE_REPORT_LINE"] = "1",
            ["ANTIPHON_FAKE_CTRL_C_CANCELS"] = "1",
            ["ANTIPHON_FAKE_REPORT_HOLD"] = holdPath,
            ["ANTIPHON_FAKE_INPUT_LOG"] = inputLog,
        };
        await using var harness = BuildHarness(
            workspace.Path, grokHome, grokExe: FakeGrokExe, grokEnvironment: env,
            configure: d => d.FinalMessageGraceSeconds = 0);

        Guid sessionId = Guid.Empty;
        using var pump = new CancellationTokenSource();
        Task? pumping = null;
        Task? catchingUp = null;
        try
        {
            using var relay = new DelegateTaskApiRelay(workspace.Path, harness.Delegation);
            const string title = "CARD-0491 interrupt";
            var run = await DelegateScriptRunner.RunAsync(
                relay.BaseUrl,
                "create", "--role", "Code", "--shared", "--kind", "Grok", "--title", title,
                "--goal", "Finish this slice.", "--dir", workspace.Path);
            run.ExitCode.ShouldBe(0, $"{run.Output}\n{relay.LastFailure}");

            await using var created = CreateContext();
            var queued = await created.AgentTasks.AsNoTracking()
                .SingleAsync(t => t.Title == title && t.WorkingDirectory == workspace.Path);

            using (var scope = harness.Provider.CreateScope())
                await scope.ServiceProvider.GetRequiredService<AgentTaskDispatcher>().TickAsync(CancellationToken.None);

            await using (var afterTick = CreateContext())
            {
                var dispatched = await afterTick.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
                dispatched.Status.ShouldBe(AgentTaskStatus.Dispatched, dispatched.FailureReason ?? "no failure reason");
                sessionId = dispatched.AgentSessionId.ShouldNotBeNull();
            }

            pumping = PumpTranscriptAsync(harness.Provider, sessionId, pump.Token);
            catchingUp = CatchUpWhileRefinementIsInFlightAsync(harness.Provider, sessionId, pump.Token);
            await harness.LaunchQueue.WaitForIdleAsync(TimeSpan.FromMinutes(2), CancellationToken.None);

            await WaitUntilAsync(async () =>
            {
                if (!File.Exists(holdPath + ".held"))
                    return false;
                var snapshot = await harness.Runner.GetSnapshotAsync(sessionId, CancellationToken.None);
                return GrokComposerScreen.Classify(snapshot.RenderedScreen) == GrokComposerState.Empty
                    && GrokComposerScreen.ShowsRunningTurn(snapshot.RenderedScreen);
            }, TimeSpan.FromSeconds(90), async () =>
            {
                string rendered;
                GrokComposerState state;
                try
                {
                    var snapshot = await harness.Runner.GetSnapshotAsync(sessionId, CancellationToken.None);
                    rendered = snapshot.RenderedScreen ?? "";
                    state = GrokComposerScreen.Classify(rendered);
                }
                catch (Exception ex)
                {
                    rendered = "(no rendered screen: " + ex.Message + ")";
                    state = GrokComposerState.Unreadable;
                }

                return $"hold={File.Exists(holdPath + ".held")} classify={state}\n{rendered}";
            });

            AgentTaskSummaryDto refined;
            using (var scope = harness.Provider.CreateScope())
            {
                refined = await scope.ServiceProvider.GetRequiredService<AgentTaskReplyService>().RefineAsync(
                    queued.Id, "Skip the preamble and finish the slice.", CancellationToken.None,
                    interruptCurrentTurn: true, requestId: Guid.NewGuid());
            }

            refined.InterruptWritten.ShouldBe("written");
            var sawOpenAtCancel = false;
            await WaitUntilAsync(async () =>
            {
                await using var db = CreateContext();
                var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
                var session = await db.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId);
                var cancelled = await db.TranscriptEntries.AsNoTracking().AnyAsync(t =>
                    t.AgentSessionId == sessionId
                    && t.Kind == TranscriptKinds.TurnEnd
                    && t.StopReason == TranscriptKinds.StopReasons.Cancelled);
                if (cancelled && task.Status == AgentTaskStatus.Dispatched && session.Status == SessionStatus.Running)
                    sawOpenAtCancel = true;
                return sawOpenAtCancel && task.Status == AgentTaskStatus.Succeeded;
            }, TimeSpan.FromSeconds(90), async () =>
            {
                await using var db = CreateContext();
                var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == queued.Id);
                var ends = await db.TranscriptEntries.AsNoTracking()
                    .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd)
                    .OrderBy(t => t.Sequence)
                    .Select(t => t.Sequence + ":" + t.StopReason)
                    .ToListAsync();
                return $"status={task.Status} reason={task.FailureReason} sawOpen={sawOpenAtCancel} ends={string.Join(",", ends)}\n{await ScreenAsync(harness, sessionId)}";
            });

            await using var verify = CreateContext();
            var settled = await verify.AgentTasks.SingleAsync(t => t.Id == queued.Id);
            settled.Status.ShouldBe(AgentTaskStatus.Succeeded);
            var sessionRow = await verify.AgentSessions.SingleAsync(s => s.Id == sessionId);
            sessionRow.Status.ShouldBe(SessionStatus.Running);
            var stopper = (RecordingSessionStopper)harness.Provider.GetRequiredService<IDelegateSessionStopper>();
            stopper.Killed.ShouldBeEmpty();

            var row = await verify.SessionQueuedMessages.SingleAsync(m =>
                m.AgentSessionId == sessionId && m.ConversationKey.StartsWith("refine:"));
            row.Status.ShouldBe(QueuedMessageStatus.Sent);
            (row.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed)
                .ShouldBeTrue($"verdict={row.DeliveryVerdict}");
            MidTurnInterruptPolicy.ReadRefinementDelivered(row.DeliveryVerdict).ShouldBe("delivered");

            var entries = await verify.TranscriptEntries.AsNoTracking()
                .Where(t => t.AgentSessionId == sessionId)
                .OrderBy(t => t.Sequence)
                .ToListAsync();
            var marker = DelegationReportFormatter.TaskMarker(queued.Id);
            var brief = entries.First(e => e.Kind == TranscriptKinds.UserPrompt
                && e.Text != null
                && e.Text.Contains(marker, StringComparison.Ordinal)
                && !PromptSubmissionMatch.IsCompleteIn(row.Body, e.Text));
            var cancelledEnd = entries.First(e => e.Kind == TranscriptKinds.TurnEnd
                && e.StopReason == TranscriptKinds.StopReasons.Cancelled
                && e.Sequence > brief.Sequence);
            var refinementPrompt = entries.First(e => e.Kind == TranscriptKinds.UserPrompt
                && e.Sequence > cancelledEnd.Sequence
                && e.Text != null
                && e.Text.Contains(marker, StringComparison.Ordinal)
                && PromptSubmissionMatch.IsCompleteIn(row.Body, e.Text));
            entries.Any(e => e.Kind == TranscriptKinds.TurnEnd
                && e.StopReason == TranscriptKinds.StopReasons.EndTurn
                && e.Sequence > refinementPrompt.Sequence).ShouldBeTrue();

            File.Exists(inputLog).ShouldBeTrue(inputLog);
            var logged = await LiveFixtureText.ReadBytesWithRetryAsync(inputLog);
            logged.Count(b => b == 0x03).ShouldBe(1);
        }
        finally
        {
            pump.Cancel();
            if (pumping is not null)
                await pumping;
            if (catchingUp is not null)
                await catchingUp;
            await CleanupAsync(harness, sessionId, workspace.Path, grokHome);
        }
    }

    /// <summary>
    /// Persists runner rows while a refinement delivery is inside its confirm wait.
    /// Starts only after that attempt is charged, so it cannot store the cancelled
    /// boundary ahead of the pump sync that flushes the row.
    /// </summary>
    private static async Task CatchUpWhileRefinementIsInFlightAsync(
        IServiceProvider provider, Guid sessionId, CancellationToken ct)
    {
        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var db = CreateContext();
                var delivering = await db.SessionQueuedMessages.AnyAsync(m =>
                    m.AgentSessionId == sessionId
                    && m.ConversationKey.StartsWith("refine:")
                    && m.DeliveryAttempts > 0, ct);
                if (delivering)
                    await runtime.CatchUpTranscriptAsync(sessionId, CancellationToken.None);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // The session may not be live yet.
            }

            try { await Task.Delay(100, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    // ---- harness -------------------------------------------------------------------------------

    internal static Harness BuildHarness(
        string workspacePath,
        string grokHome,
        string grokExe,
        string? claudeExe = null,
        Action<DelegationSettings>? configure = null,
        bool fakeReportLine = true,
        Dictionary<string, string>? grokEnvironment = null,
        string[]? grokArgs = null)
    {
        var sessionLogPath = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-runner-{Guid.NewGuid():N}");
        var runner = new RecordingRunnerClient(new DirectSessionRunnerClient(sessionLogPath, ptyBackend: ModernBackend));

        var delegation = new DelegationSettings
        {
            // The fixture database is shared: leftover Dispatched rows from other suites must never
            // eat this harness's dispatch budget (CLAUDE.md — never assert on a global count).
            MaxConcurrentTasks = 512,
            AllowedRoots = [],
            PoolReservedForCallerMinutes = 0,
            PoolIdleRetireMinutes = 600,
            // A delegate that reports in seconds must not be swept as stalled mid-test.
            SubagentGraceMinutes = 0,
            CheckEnabled = false,
        };
        configure?.Invoke(delegation);

        var services = new ServiceCollection();
        // Warning-and-up to the console, which TUnit captures per test: OnTurnEndAsync swallows any
        // settlement exception as a Warning, so with no sink a settle that threw is indistinguishable
        // from one that never fired - both tests here sat red for four days reading "never settled"
        // with the real cause (a missing DI registration) logged into nothing (CARD-0230).
        services.AddLogging(b => b.AddConsole().SetMinimumLevel(LogLevel.Warning));
        services.AddDbContext<AppDbContext>(options =>
            options.UseNpgsql(TestDbFixture.ConnectionString, npgsql =>
            {
                npgsql.MigrationsAssembly(AppDbContext.MigrationsAssembly);
                npgsql.SetPostgresVersion(16, 0);
            }));
        services.AddSingleton<IEventBus, MockEventBus>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton(Options.Create(new AgentSessionSettings()));
        services.AddSingleton(Options.Create(new SupervisionSettings
        {
            DeliveryVerification = new DeliveryVerificationSettings
            {
                PollIntervalMs = 200,
                TranscriptConfirmTimeoutSeconds = 25,
            },
        }));
        services.AddSingleton(Options.Create(new ChannelBridgeSettings()));
        services.AddSingleton(Options.Create(delegation));
        services.AddOptions<AgentRegistrySettings>().Configure(s =>
        {
            s.DefaultDefinition = "claude";
            s.GrokCredentialProbeEnabled = false;
            s.Definitions["claude"] = new AgentDefinition
            {
                Kind = "ClaudeCode",
                // Unresolvable unless a test asks for a real one: the Grok capstone must not be able
                // to start a Claude by accident, and a launch that tried would fail loudly.
                Exe = claudeExe ?? "claude-not-configured-for-this-test",
            };
            s.Definitions["grok"] = new AgentDefinition
            {
                Kind = "Grok",
                Exe = grokExe,
                ArgsTemplate = grokArgs?.ToList() ?? ["--always-approve", "--no-alt-screen"],
                // Where fakegrok writes its session files, and — the same value, read off the launch
                // env — where the runner's GrokTranscriptTailer looks for updates.jsonl.
                Env = grokEnvironment ?? GrokLaunchEnv(grokHome, fakeReportLine),
            };
        });
        services.AddSingleton<AgentRegistry>();
        services.AddSingleton<ISessionRunnerClient>(runner);
        services.AddSingleton<IAgentProtocolAdapterFactory, AgentProtocolAdapterFactory>();
        services.AddSingleton<IWorkspaceHookRunner, Antiphon.Server.Infrastructure.WorkspaceHooks.WorkspaceHookRunner>();
        services.AddScoped<WorkspaceHookService>();
        services.AddSingleton<AgentSessionLaunchQueue>();
        services.TryAddScoped<IAgentSessionLaunchQueueStore, AgentSessionLaunchQueueStore>();
        // Without this, PersistTranscriptAsync returns empty and the Grok rules ack is never
        // stored, so rules init waits out its deadline (CARD-0870).
        services.AddSingleton(Options.Create(new SessionStateSettings()));
        services.AddSingleton<ISessionStateLoader, SessionStateLoader>();
        services.AddSingleton<SessionStateStore>();
        services.TryAddScoped<ISessionRuntimeActionStore, SessionRuntimeActionStore>();
        services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        services.AddSingleton<SessionRuntimeActionCoordinator>();
        services.AddSingleton<AgentSessionRuntime>();
        services.TryAddScoped<IAgentSessionRuntimeStore, AgentSessionRuntimeStore>();
        services.TryAddScoped<ISessionMessageQueueStore, SessionMessageQueueStore>();
        services.AddSingleton<SessionMessageQueueService>();
        services.TryAddScoped<IAgentTaskReplyStore, AgentTaskReplyStore>();
        services.AddSingleton<AgentTaskReplyService>();
        services.AddSingleton<IDelegateSessionStopper, RecordingSessionStopper>();
        services.AddSingleton<DelegationWorkspaceResolver>();
        // Settlement resolves the report's deliverable pointer through GitWorkspaceService since
        // c4d7e0d (2026-08-26); without it SettleAsync throws before SaveChanges and the task stays
        // Dispatched forever (CARD-0230). The helper is the one registration (CARD-0297).
        services.AddDelegationWorktreeGraph(new GitSettings
        {
            WorktreeBasePath = Path.Combine(Path.GetTempPath(), $"antiphon-e2e-wt-{Guid.NewGuid():N}"),
        });
        services.TryAddScoped<IAgentTaskStore, AgentTaskStore>();
        services.AddScoped<AgentTaskService>();
        services.TryAddScoped<IAgentSessionStore, AgentSessionStore>();
        services.AddScoped<AgentSessionService>();
        services.AddPhase9DispatcherStore();
        services.AddScoped<AgentTaskDispatcher>();
        // The deployment's own backend, stated rather than inherited: the brief ceilings are
        // conditional on it (CARD-0037) and this whole file turns on which ones are in force.
        services.AddSingleton(sp => new PtyDeliveryProfile(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<PtyDeliveryProfile>>(),
            sp.GetRequiredService<IOptions<DelegationSettings>>(),
            TimeProvider.System,
            backendOverride: ModernBackend));

        var provider = services.BuildServiceProvider();
        return new Harness(
            provider,
            runner,
            provider.GetRequiredService<AgentSessionLaunchQueue>(),
            delegation,
            workspacePath);
    }

    internal sealed record Harness(
        ServiceProvider Provider,
        RecordingRunnerClient Runner,
        AgentSessionLaunchQueue LaunchQueue,
        DelegationSettings Delegation,
        string WorkspacePath) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            foreach (var session in await Runner.ListAsync(CancellationToken.None))
                await NativePtyDiagnostics.CaptureAsync(Runner, session.SessionId, "grok-delegate");
            await Runner.DisposeAsync();
            await Provider.DisposeAsync();
        }
    }

    /// <summary>
    /// Stands in for <c>SessionRunnerEventPump</c> by driving the runtime's OWN catch-up, which is
    /// the same persistence the pump's reconnect path uses — and, because it is the real thing,
    /// carries the turn-boundary flush that settles the task with nothing in the test calling it.
    /// </summary>
    internal static async Task PumpTranscriptAsync(IServiceProvider provider, Guid sessionId, CancellationToken ct)
    {
        var runtime = provider.GetRequiredService<AgentSessionRuntime>();
        using var worker = new SessionRuntimeActionHostedService(provider.GetRequiredService<SessionRuntimeActionCoordinator>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try { await runtime.SyncTranscriptAsync(sessionId, CancellationToken.None); }
                catch (Exception) { /* the session may not be live yet, or already gone */ }
                try { await Task.Delay(150, ct); }
                catch (OperationCanceledException) { break; }
            }
        }
        finally { await worker.StopAsync(CancellationToken.None); }
    }

    internal static async Task WaitUntilAsync(
        Func<Task<bool>> condition, TimeSpan timeout, Func<Task<string>> failure)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
                return;
            await Task.Delay(250);
        }

        throw new ShouldAssertException(await failure());
    }

    private static async Task<string> ScreenAsync(Harness harness, Guid sessionId)
    {
        try
        {
            var snapshot = await harness.Runner.GetSnapshotAsync(sessionId, CancellationToken.None);
            return snapshot.RawOutput ?? string.Empty;
        }
        catch (Exception ex)
        {
            return $"(no screen: {ex.Message})";
        }
    }

    private static Dictionary<string, string> GrokLaunchEnv(string grokHome, bool fakeReportLine)
    {
        var env = new Dictionary<string, string> { ["GROK_HOME"] = grokHome };
        if (fakeReportLine)
            env["ANTIPHON_FAKE_REPORT_LINE"] = "1";
        return env;
    }

    private static async Task<string> DescribeUnmarkedNudgeTimeoutAsync(
        Guid taskId, Guid sessionId, Harness harness)
    {
        await using var db = CreateContext();
        var task = await db.AgentTasks.AsNoTracking().SingleAsync(t => t.Id == taskId);
        var latestEnd = await db.TranscriptEntries.AsNoTracking()
            .Where(t => t.AgentSessionId == sessionId && t.Kind == TranscriptKinds.TurnEnd)
            .OrderByDescending(t => t.Sequence)
            .FirstOrDefaultAsync();
        SessionQueuedMessage? nudge = null;
        if (task.ReportNudgeMessageId is Guid nid)
            nudge = await db.SessionQueuedMessages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == nid);
        return
            $"task {DelegationReportFormatter.Short(task.Id)} id={task.Id} status={task.Status} "
            + $"nudgedSeq={task.ReportNudgedSequence} boundarySeq={latestEnd?.Sequence} "
            + $"nudge.CreatedAt={nudge?.CreatedAt:o} boundary.CreatedAt={latestEnd?.CreatedAt:o} "
            + $"nudge.SentAt={nudge?.SentAt:o}. Screen:\n{await ScreenAsync(harness, sessionId)}";
    }

    /// <summary>Where fakegrok — and the tailer — agree a session's files live.</summary>
    private static string SessionFile(string grokHome, string cwd, Guid sessionId, string name) =>
        Path.Combine(
            grokHome, "sessions", Uri.EscapeDataString(Path.GetFullPath(cwd)), sessionId.ToString("D"), name);

    private static async Task SeedEntryAsync(
        Guid sessionId, string kind, string? text, string? apiCallId,
        int? inputTokens = null, int? outputTokens = null)
    {
        await using var db = CreateContext();
        var seq = await db.TranscriptEntries
            .Where(t => t.AgentSessionId == sessionId)
            .MaxAsync(t => (long?)t.Sequence) ?? 0;
        db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(),
            AgentSessionId = sessionId,
            Sequence = seq + 1,
            Kind = kind,
            Text = text,
            ApiCallId = apiCallId,
            StopReason = kind == TranscriptKinds.TurnEnd ? "end_turn" : null,
            InputTokens = inputTokens,
            OutputTokens = outputTokens,
            Timestamp = DateTime.UtcNow,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private static async Task CleanupAsync(Harness harness, Guid sessionId, string workspacePath, string grokHome)
    {
        if (sessionId != Guid.Empty)
        {
            try { await harness.Runner.KillAsync(sessionId, CancellationToken.None); }
            catch (Exception) { /* best effort */ }

            await using var db = CreateContext();
            await db.SessionQueuedMessages.Where(m => m.AgentSessionId == sessionId).ExecuteDeleteAsync();
            // Persist admits a SessionRuntimeAction per row, and that foreign key restricts
            // transcript deletion (CARD-0870).
            await db.SessionRuntimeActions.Where(a => a.AgentSessionId == sessionId).ExecuteDeleteAsync();
            await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).ExecuteDeleteAsync();
            await db.AgentTasks.Where(t => t.AgentSessionId == sessionId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.AgentSessionId, (Guid?)null));
            await db.AgentSessions.Where(s => s.Id == sessionId).ExecuteDeleteAsync();
        }

        try { Directory.Delete(grokHome, recursive: true); } catch (Exception) { /* best effort */ }
        _ = workspacePath;
    }

    private static AppDbContext CreateContext() => new(TestDbFixture.CreateDbContextOptions());

    /// <summary>A real directory on disk — the workspace resolver verifies existence.</summary>
    private sealed class TempWorkspace : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-grok-e2e").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); }
            catch (IOException) { /* a delegate's stray file lock must not fail the test */ }
        }
    }
}

/// <summary>
/// The launch spec, kept, for every session the runner is asked to start — the argv the delegate
/// process really received, observed at the last seam before the OS rather than recomposed from the
/// dispatcher afterwards. Everything else forwards verbatim to a real
/// <see cref="DirectSessionRunnerClient"/>.
/// </summary>
internal sealed class RecordingRunnerClient : ISessionRunnerClient, IAsyncDisposable
{
    private readonly DirectSessionRunnerClient _inner;
    private readonly Dictionary<Guid, AgentLaunchSpec> _specs = [];
    private readonly object _gate = new();

    public RecordingRunnerClient(DirectSessionRunnerClient inner) => _inner = inner;
    public Func<Guid, string, CancellationToken, Task>? AfterInputAsync { get; set; }

    public AgentLaunchSpec? SpecFor(Guid sessionId)
    {
        lock (_gate)
            return _specs.TryGetValue(sessionId, out var spec) ? spec : null;
    }

    public Task<SessionRunnerSessionDto> StartAsync(Guid sessionId, AgentLaunchSpec spec, CancellationToken ct)
    {
        lock (_gate)
            _specs[sessionId] = spec;
        return _inner.StartAsync(sessionId, spec, ct);
    }

    public Task<RunnerCapabilitiesDto?> GetCapabilitiesAsync(CancellationToken ct) =>
        // Through the interface: the in-proc client does not override this default member, and its
        // "cannot say" answer is what leaves PtyDeliveryProfile's local decision standing.
        ((ISessionRunnerClient)_inner).GetCapabilitiesAsync(ct);

    public Task<IReadOnlyList<SessionRunnerSessionDto>> ListAsync(CancellationToken ct) => _inner.ListAsync(ct);

    public Task<SessionRunnerSessionDto> GetAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetAsync(sessionId, ct);

    public Task<SessionRunnerBufferDto> GetBufferAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetBufferAsync(sessionId, ct);

    public Task<SessionRunnerSnapshotDto> GetSnapshotAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetSnapshotAsync(sessionId, ct);

    public Task<SessionRunnerTranscriptDto> GetTranscriptAsync(Guid sessionId, CancellationToken ct) =>
        _inner.GetTranscriptAsync(sessionId, ct);

    public async Task SendInputAsync(Guid sessionId, string input, CancellationToken ct)
    {
        await _inner.SendInputAsync(sessionId, input, ct);
        if (AfterInputAsync is { } after) await after(sessionId, input, ct);
    }

    public Task<RunnerConditionalInputResult> SendConditionalInputAsync(
        Guid sessionId, RunnerConditionalInputRequest request, CancellationToken ct) =>
        _inner.SendConditionalInputAsync(sessionId, request, ct);

    public Task ClearLiveBufferAsync(Guid sessionId, CancellationToken ct) =>
        _inner.ClearLiveBufferAsync(sessionId, ct);

    public Task ResizeAsync(Guid sessionId, int cols, int rows, CancellationToken ct) =>
        _inner.ResizeAsync(sessionId, cols, rows, ct);

    public Task<SessionRunnerSessionDto> KillAsync(Guid sessionId, CancellationToken ct) =>
        _inner.KillAsync(sessionId, ct);

    public IAsyncEnumerable<SessionRunnerEvent> StreamEventsAsync(CancellationToken ct) =>
        _inner.StreamEventsAsync(ct);

    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}

/// <summary>
/// <c>POST /api/agent-tasks</c> over real HTTP, answered by the real
/// <see cref="AgentTaskService.CreateAsync"/>.
///
/// <para>An <see cref="HttpListener"/> rather than a test host because the point is to run
/// the delegate command exactly as an agent runs it — and because booting the whole application would
/// bring its hosted dispatcher with it, which would race this test for its own task.</para>
///
/// <para>The one thing this relay decides for itself is the CALLER, and it decides it the way the
/// mapped route does for a request with no task token: no parent, no reply routing, the caller's
/// working directory (<c>AgentTaskEndpoints.ResolveCallerAsync</c>). Everything after that —
/// validation, the role policy, the kind allowlist, tier resolution, the stored row and its events —
/// is the shipped service.</para>
/// </summary>
internal sealed class DelegateTaskApiRelay : IDisposable
{
    // Mirrors the application's own configuration (Program.cs: web defaults + string enums), so a
    // body the real endpoint would reject cannot quietly succeed here.
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly HttpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _pump;
    private readonly string _callerDirectory;
    private readonly DelegationSettings _settings;

    public DelegateTaskApiRelay(string callerDirectory, DelegationSettings settings)
    {
        _callerDirectory = callerDirectory;
        _settings = settings;
        BaseUrl = EphemeralHttpListener.BindLoopback(out _listener);
        _pump = Task.Run(PumpAsync);
    }

    public string BaseUrl { get; }

    /// <summary>Whatever the service threw, so a failed script run can say why rather than "exit 1".</summary>
    public Exception? LastFailure { get; private set; }

    private async Task PumpAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext context;
            try { context = await _listener.GetContextAsync(); }
            catch (Exception) { return; /* stopped */ }

            try
            {
                await HandleAsync(context);
            }
            catch (Exception ex)
            {
                LastFailure = ex;
                var problem = Encoding.UTF8.GetBytes(
                    JsonSerializer.Serialize(new { detail = ex.Message }, Json));
                context.Response.StatusCode = 500;
                context.Response.ContentType = "application/json";
                try
                {
                    await context.Response.OutputStream.WriteAsync(problem);
                    context.Response.Close();
                }
                catch (Exception) { /* the client may already be gone */ }
            }
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
        var raw = await reader.ReadToEndAsync();
        var request = JsonSerializer.Deserialize<CreateAgentTaskRequest>(raw, Json)
            ?? throw new InvalidOperationException($"the delegate command posted a body that is not a create request: {raw}");

        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var service = new AgentTaskService(
            new AgentTaskStore(db),
            new DelegationWorkspaceResolver(NullLogger<DelegationWorkspaceResolver>.Instance),
            Options.Create(_settings),
            new MockEventBus(),
            new RecordingSessionStopper(),
            TimeProvider.System,
            NullLogger<AgentTaskService>.Instance);

        var created = await service.CreateAsync(
            request,
            new AgentTaskService.Caller(null, null, _callerDirectory),
            CancellationToken.None);

        var payload = JsonSerializer.SerializeToUtf8Bytes(created, Json);
        context.Response.StatusCode = 201;
        context.Response.ContentType = "application/json";
        await context.Response.OutputStream.WriteAsync(payload);
        context.Response.Close();
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _listener.Stop(); } catch (Exception) { /* already stopped */ }
        try { _pump.Wait(TimeSpan.FromSeconds(5)); } catch (Exception) { /* pump is best-effort */ }
        _listener.Close();
        _cts.Dispose();
    }
}