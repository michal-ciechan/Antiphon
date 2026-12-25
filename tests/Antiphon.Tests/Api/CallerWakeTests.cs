using Antiphon.Server.Application.Interfaces;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Antiphon.Server.Api.Endpoints;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Api;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public partial class CallerWakeTests
{
    [Test]
    public async Task Adopted_caller_wakes_for_an_unread_report_and_a_withheld_shortfall()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false);
        rig.Caller.DialogAdopted = true;
        var (taskId, _) = await rig.SettleReviewAsync();
        await rig.FlushAsync();
        var row = await rig.RowAsync(taskId);
        row.LastWithholdReason.ShouldBe(DialogDeliveryAdmission.AdoptedSession);
        row.DeliveryAttempts.ShouldBe(0);

        var agentId = Guid.NewGuid();
        var (token, hash) = AgentTaskService.NewToken();
        var now = rig.World.Clock.GetUtcNow().UtcDateTime;
        DateTime generation;
        await using (var db = rig.World.CreateContext())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == rig.World.CallerSessionId);
            generation = session.StartedAt;
            session.DelegationTokenHash = hash;
            session.StandingAgentId = agentId;
            var reminder = new SessionQueuedMessage
            {
                Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = row.Sequence + 1,
                Origin = QueuedMessageOrigin.System, NoteHeader = KeepSixReminderText.NoteHeader,
                CreatedAt = now.AddDays(-12), Body = "Old shortfall", WithholdCount = 1,
                FirstWithheldAt = now.AddDays(-12), LastWithheldAt = now.AddDays(-12),
                LastWithholdReason = DialogDeliveryAdmission.AdoptedSession,
            };
            db.AddRange(new Agent
            {
                Id = agentId, Name = "Wake caller", Slug = "wake-caller", BoardId = rig.World.Board.Id,
                PersistentSessionId = session.Id.ToString(), WorkingDirectory = session.Cwd,
                CreatedAt = now, UpdatedAt = now,
            }, new AgentBundleAttachment { AgentId = agentId, BundleKey = InstructionBundles.Orchestrator, CreatedAt = now },
                new KeepSixOrchestrator
                {
                    AgentId = agentId, Enabled = true, Target = 6, EnabledAt = now.AddDays(-12),
                    LastReminderEnqueuedAt = reminder.CreatedAt, OutstandingMessageId = reminder.Id, UpdatedAt = now,
                }, reminder, new Card
                {
                    Id = Guid.NewGuid(), Identifier = "WAKE-1", Title = "Available work",
                    BoardId = rig.World.Board.Id, BoardColumnId = rig.World.Card.BoardColumnId,
                    Status = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now,
                });
            await db.SaveChangesAsync();
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => rig.World.CreateContext());
        builder.Services.AddSingleton<TimeProvider>(rig.World.Clock);
        builder.Services.AddDispatchConcurrencySettingsStore();
        builder.Services.AddScoped<DispatchConcurrencySettingsService>();
        builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.IKeepSixShortfallStore, KeepSixShortfallStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.IAdvisoryLocks, EfAdvisoryLocks>();
        builder.Services.AddScoped<KeepSixShortfall>();
        builder.Services.AddScoped<ICallerWakeStore, CallerWakeStore>();
        builder.Services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        builder.Services.AddScoped<CallerWakeService>();
        builder.Services.AddScoped<IKeepSixStore, KeepSixStore>();
        builder.Services.TryAddScoped<ISetBasedWriter, EfSetBasedWriter>();
        builder.Services.AddScoped<KeepSixService>();
        builder.Services.AddMemoryCache();
        await using var app = builder.Build();
        app.MapKeepSixEndpoints();
        await app.StartAsync();

        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        var path = $"/api/orchestrators/{agentId}/caller-wake";
        using (var anonymous = await http.PostAsync(path, null))
            anonymous.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        http.DefaultRequestHeaders.Add(AgentTaskEndpoints.TokenHeader, token);
        using (var other = await http.PostAsync($"/api/orchestrators/{Guid.NewGuid()}/caller-wake", null))
            other.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        async Task<JsonElement> PollAsync()
        {
            using var response = await http.PostAsync(path, null);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, "the independent caller wake route");
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }
        var sessionId = rig.World.CallerSessionId;
        string BoundPath(Guid conversation, DateTime started) =>
            $"/api/orchestrators/{agentId}/caller-wake?conversationId={conversation}&generation={Uri.EscapeDataString(started.ToString("O"))}";
        path = BoundPath(sessionId, generation);
        var early = await PollAsync();
        early.GetProperty("reportTaskIds").GetArrayLength().ShouldBe(0);
        early.GetProperty("shortfall").GetInt32().ShouldBe(0);
        early.GetProperty("unlistedReportCount").GetInt32().ShouldBe(0, "V-4: the hook reads this JSON name");

        rig.World.Clock.Advance(TimeSpan.FromMinutes(11));
        async Task<bool> HasAttentionAsync()
        {
            await using var db = rig.World.CreateContext();
            var items = await AttentionService.BuildUnreadReportItemsAsync(new AttentionStore(db), rig.World.Clock.GetUtcNow().UtcDateTime, default);
            return items.Any(i => i.SessionId == rig.World.CallerSessionId);
        }
        (await HasAttentionAsync()).ShouldBeTrue();
        await BridgeQueueHarness.InsertEntryAsync(sessionId, "AssistantText", "Busy again",
            connectionString: rig.World.Schema.ConnectionString);
        var busy = await PollAsync();
        busy.GetProperty("reportTaskIds").GetArrayLength().ShouldBe(0, "a busy turn cannot consume the report");
        busy.GetProperty("shortfall").GetInt32().ShouldBe(0);
        await using (var db = rig.World.CreateContext())
            await db.TranscriptEntries.Where(t => t.AgentSessionId == sessionId).ExecuteDeleteAsync();
        (await PollAsync()).GetProperty("reportTaskIds").GetArrayLength().ShouldBe(0, "unknown turn state");
        await rig.EndCallerTurnAsync();
        foreach (var stale in new[] { BoundPath(Guid.NewGuid(), generation), BoundPath(sessionId, generation.AddSeconds(-1)) })
        {
            using var rejected = await http.PostAsync(stale, null);
            rejected.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }
        var checkout = C1514Support.RepoRoot();
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(checkout, ".claude", "settings.json")));
        var stop = settings.RootElement.GetProperty("hooks").GetProperty("Stop")[0].GetProperty("hooks")[0];
        stop.GetProperty("asyncRewake").GetBoolean().ShouldBeTrue();
        var start = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
        };
        var script = stop.GetProperty("args")[0].GetString()!.Replace("${CLAUDE_PROJECT_DIR}", checkout);
        start.ArgumentList.Add(script);
        start.Environment["ANTIPHON_SESSION_ID"] = sessionId.ToString();
        start.Environment["ANTIPHON_SESSION_GENERATION"] = generation.ToString("O");
        start.Environment["ANTIPHON_ORCHESTRATOR"] = "1";
        start.Environment.Remove("ANTIPHON_TASK_ID");
        start.Environment["ANTIPHON_HOOK_STATE_DIR"] = rig.World.CallerDirectory;
        start.Environment["ANTIPHON_AGENT_ID"] = agentId.ToString();
        start.Environment["ANTIPHON_TASK_TOKEN"] = token;
        start.Environment["ANTIPHON_API"] = http.BaseAddress!.ToString();
        using var hook = Process.Start(start)!;
        try
        {
            await hook.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { hook_event_name = "Stop", session_id = sessionId }));
            hook.StandardInput.Close();
            await hook.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            hook.ExitCode.ShouldBe(2, "Claude's native idle wake");
            var nudge = await hook.StandardError.ReadToEndAsync();
            nudge.ShouldContain(taskId.ToString());
            nudge.ShouldContain("shortfall");
            // The caller runs each status line as given. Another notice on the same line becomes
            // extra CLI arguments, and the CLI then refuses the read (review 16611b04).
            var statusLines = nudge.Split('\n').Where(l => l.Contains(" delegate status ", StringComparison.Ordinal)).ToArray();
            statusLines.ShouldNotBeEmpty();
            statusLines.ShouldAllBe(l => l.TrimEnd().EndsWith(" delegate status " + taskId, StringComparison.Ordinal),
                "each status command stands alone on its line: " + nudge);
            (await hook.StandardOutput.ReadToEndAsync()).ShouldBeEmpty();
        }
        finally
        {
            if (!hook.HasExited) hook.Kill(entireProcessTree: true);
            await hook.WaitForExitAsync();
        }

        var duplicate = await PollAsync();
        duplicate.GetProperty("reportTaskIds").GetArrayLength().ShouldBe(0);
        duplicate.GetProperty("shortfall").GetInt32().ShouldBe(0);
        rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
        var relisted = await PollAsync();
        relisted.GetProperty("reportTaskIds")[0].GetGuid().ShouldBe(taskId);
        relisted.GetProperty("unlistedReportCount").GetInt32().ShouldBe(0, "V-4: one owed report, none unlisted");
        await rig.World.Services.GetRequiredService<AgentTaskService>().GetAsync(taskId, default, rig.World.CallerSessionId);
        rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
        var afterRead = await PollAsync();
        afterRead.GetProperty("reportTaskIds").GetArrayLength().ShouldBe(0);
        (await HasAttentionAsync()).ShouldBeFalse();
        afterRead.GetProperty("shortfall").GetInt32().ShouldBeGreaterThan(0);
        rig.Caller.SubmittedBodies.ShouldBeEmpty();
        (await rig.RowAsync(taskId)).Status.ShouldBe(QueuedMessageStatus.Pending);
        (await rig.NotificationAsync(taskId))!.ConfirmingPromptSequence.ShouldBeNull();
    }

    [Test]
    public async Task Ordinary_report_needs_a_settlement_receipt_after_queue_retention()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0);
        var caller = rig.World.CallerSessionId;
        var id = Guid.NewGuid();
        var now = rig.World.Clock.GetUtcNow().UtcDateTime;
        const string first = "The first report is waiting for a review.";
        await using var db = rig.World.CreateContext();
        db.AgentTasks.Add(new AgentTask
        {
            Id = id, RootTaskId = id, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Debug,
            Title = "Ordinary report", Goal = "Debug", WorkingDirectory = rig.World.CallerDirectory,
            Status = AgentTaskStatus.Blocked, Result = first, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = caller, CreatedAt = now.AddDays(-3), CompletedAt = now.AddDays(-2),
        });
        await db.SaveChangesAsync();
        Task<bool> Owed() => CallerWakeStore.OwedReports(db, rig.World.Clock.GetUtcNow().UtcDateTime, caller)
            .AnyAsync(t => t.Id == id);
        (await Owed()).ShouldBeTrue("enqueue recovery has not run");

        // A pre-upgrade queue entry can be Sent/Delivered with only a screen advance.
        var message = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = caller, Sequence = 1, SourceTaskId = id,
            ConversationKey = $"task:{id:N}", Origin = QueuedMessageOrigin.Delegation,
            Body = first, ContentDigest = DelegationNoteDigest.Compute(first),
            CreatedAt = now.AddDays(-2).AddMinutes(1), Status = QueuedMessageStatus.Sent,
            SentAt = now.AddDays(-2).AddMinutes(2), DeliveryVerdict = DeliveryVerdict.Delivered,
            LastDeliveryBaselineSequence = 0, ChannelReplyDiscoveryClosedAt = now.AddDays(-2).AddMinutes(3),
        };
        await BridgeQueueHarness.InsertEntryAsync(caller, "QueuedUserPrompt", first, connectionString: rig.World.Schema.ConnectionString);
        db.Add(message);
        await db.SaveChangesAsync();
        (await Owed()).ShouldBeTrue("a screen verdict cannot close an ordinary completion");
        var audit = Options.Create(new AuditSettings());
        var retention = new DataRetentionService(new DataRetentionStore(db, new EfUnitOfWork(db)), new EfUnitOfWork(db),
            Options.Create(new RetentionSettings { QueuedMessageRetentionDays = 1 }),
            audit, rig.World.Clock, NullLogger<DataRetentionService>.Instance,
            new AuditService(new AuditStore(db), new EfUnitOfWork(db), new EfSetBasedWriter(db), audit));
        (await retention.PruneQueuedMessagesAsync(default)).ShouldBe(1);
        (await Owed()).ShouldBeTrue("the enqueue stamp survived retention, the caller still owes a read");

        var service = rig.World.Services.GetRequiredService<AgentTaskService>();
        await service.GetAsync(id, default, Guid.NewGuid());
        (await Owed()).ShouldBeTrue();
        await service.GetAsync(id, default, caller);
        (await Owed()).ShouldBeFalse();

        rig.World.Clock.Advance(TimeSpan.FromMinutes(20));
        var settled = rig.World.Clock.GetUtcNow().UtcDateTime;
        const string second = "The second settlement completed the repair.";
        await db.AgentTasks.Where(t => t.Id == id).ExecuteUpdateAsync(setters => setters
            .SetProperty(t => t.Status, AgentTaskStatus.Succeeded)
            .SetProperty(t => t.Result, second)
            .SetProperty(t => t.CompletedAt, settled));
        (await Owed()).ShouldBeTrue("the prior settlement's parent read cannot close the new report");
        await rig.Queue.EnqueueAsync(caller, second, MessageSendMode.WhenIdle, default,
            QueuedMessageOrigin.Delegation, $"task:{id:N}", id, DelegationNoteDigest.Compute(second));
        await rig.FlushAsync();
        (await rig.CallerPromptsAsync()).ShouldContain(p => p.Text != null && p.Text.Contains(second));
        (await Owed()).ShouldBeFalse("the complete submitted prompt closes this settlement");
        await db.SessionQueuedMessages.Where(m => m.SourceTaskId == id).ExecuteUpdateAsync(setters => setters
            .SetProperty(m => m.ChannelReplyDiscoveryClosedAt, settled));
        rig.World.Clock.Advance(TimeSpan.FromDays(2));
        (await retention.PruneQueuedMessagesAsync(default)).ShouldBeGreaterThan(0);
        (await Owed()).ShouldBeFalse("the receipt outlives its queue row");
    }

    [Test]
    public async Task A_turn_that_starts_before_the_claim_spends_neither_cooldown()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false);
        rig.Caller.DialogAdopted = true;
        var (taskId, _) = await rig.SettleReviewAsync();
        await rig.FlushAsync();
        var row = await rig.RowAsync(taskId);
        var sessionId = rig.World.CallerSessionId;
        var agentId = Guid.NewGuid();
        var (token, hash) = AgentTaskService.NewToken();
        var now = rig.World.Clock.GetUtcNow().UtcDateTime;
        DateTime generation;
        await using (var db = rig.World.CreateContext())
        {
            var session = await db.AgentSessions.SingleAsync(s => s.Id == sessionId);
            generation = session.StartedAt;
            session.DelegationTokenHash = hash;
            session.StandingAgentId = agentId;
            db.AddRange(new Agent
            {
                Id = agentId, Name = "Race caller", Slug = "race-caller", BoardId = rig.World.Board.Id,
                PersistentSessionId = session.Id.ToString(), WorkingDirectory = session.Cwd,
                CreatedAt = now, UpdatedAt = now,
            }, new AgentBundleAttachment { AgentId = agentId, BundleKey = InstructionBundles.Orchestrator, CreatedAt = now });
            db.AddRange(WithheldShortfall(rig, agentId, sessionId, row.Sequence + 1, now, now.AddDays(-12)));
            await db.SaveChangesAsync();
        }
        await rig.EndCallerTurnAsync();
        rig.World.Clock.Advance(TimeSpan.FromMinutes(11));

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddScoped(_ => rig.World.CreateContext());
        builder.Services.AddSingleton<TimeProvider>(rig.World.Clock);
        builder.Services.AddDispatchConcurrencySettingsStore();
        builder.Services.AddScoped<DispatchConcurrencySettingsService>();
        builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.IKeepSixShortfallStore, KeepSixShortfallStore>();
        builder.Services.AddScoped<Antiphon.Server.Application.Interfaces.IAdvisoryLocks, EfAdvisoryLocks>();
        builder.Services.AddScoped<KeepSixShortfall>();
        builder.Services.AddScoped<ICallerWakeStore, CallerWakeStore>();
        builder.Services.TryAddScoped<IUnitOfWork, EfUnitOfWork>();
        builder.Services.AddScoped<CallerWakeService>();
        builder.Services.AddMemoryCache();
        await using var app = builder.Build();
        async Task<CallerWakeService.Wake?> PollAsync(Func<CancellationToken, Task>? gate = null)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var wake = scope.ServiceProvider.GetRequiredService<CallerWakeService>();
            wake.ClaimGate = gate;
            return await wake.PollAsync(agentId, sessionId, generation, token, CancellationToken.None);
        }
        async Task<DateTime?> ReminderClaimAsync()
        {
            await using var db = rig.World.CreateContext();
            return await db.KeepSixOrchestrators.Where(r => r.AgentId == agentId)
                .Select(r => r.LastReminderEnqueuedAt).SingleAsync();
        }
        var unclaimed = await ReminderClaimAsync();

        // The operator's next prompt commits after the idle observation and before either claim.
        var started = 0;
        var raced = await PollAsync(async ct =>
        {
            started++;
            await BridgeQueueHarness.InsertEntryAsync(sessionId, TranscriptKinds.UserPrompt, "The operator starts a turn.",
                connectionString: rig.World.Schema.ConnectionString);
        });
        started.ShouldBe(1, "the turn starts inside the eligibility-to-claim window");
        raced.ShouldNotBeNull();
        raced.ReportTaskIds.ShouldBeEmpty("a turn began before the report claim");
        raced.Shortfall.ShouldBe(0, "a turn began before the keep-six claim");
        raced.Idle.ShouldBeFalse();
        (await ReminderClaimAsync()).ShouldBe(unclaimed, "the keep-six cooldown is not spent");

        await rig.EndCallerTurnAsync();
        var next = await PollAsync();
        next.ShouldNotBeNull();
        next.ReportTaskIds.ShouldContain(taskId, "the report cooldown was not spent by the raced poll");
        next.Shortfall.ShouldBeGreaterThan(0, "the keep-six cooldown was not spent by the raced poll");
    }

    [Test]
    public async Task Canceled_settlement_keeps_a_confirmed_identical_report_out_of_the_wake()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0);
        var caller = rig.World.CallerSessionId;
        var now = rig.World.Clock.GetUtcNow().UtcDateTime;
        var cancelAt = now.AddMinutes(-11);
        var cutoff = now - CallerWakeService.ReportInterval;
        var blockedAt = cancelAt.AddHours(-5);
        var repliedAt = blockedAt.AddMinutes(30);
        var earlier = cancelAt.AddDays(-3);
        var replacedAt = cancelAt.AddDays(-1);
        var agedAt = now.AddDays(-60);
        var priorAt = cancelAt.AddDays(-4);
        // Newline and quote so a raw-JSON compare cannot pass for the extracted text.
        const string identical = "delivered line\nkeeps \"quotes\"";
        const string replacedText = "a later settlement replaced the report";
        const string agedText = "sixty day unread success";
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        string Snapshot(string raw) => JsonSerializer.Serialize(new { rawResult = raw }, json);

        var bySnapshot = Guid.NewGuid();
        var byReceipt = Guid.NewGuid();
        var aged = Guid.NewGuid();
        var replaced = Guid.NewGuid();
        var unread = Guid.NewGuid();
        var laterBlocked = Guid.NewGuid();
        var malformed = Guid.NewGuid();

        AgentTask Row(Guid id, AgentTaskStatus status, string result, DateTime completedAt,
            DateTime? receivedAt = null) => new()
        {
            Id = id, RootTaskId = id, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Debug,
            Title = "Wake " + id.ToString()[..8], Goal = "Wake", WorkingDirectory = rig.World.CallerDirectory,
            Status = status, Result = result, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = caller, CreatedAt = completedAt.AddDays(-1), CompletedAt = completedAt,
            ReceivedReportCompletedAt = receivedAt,
            ReceivedReportSessionId = receivedAt is null ? null : caller,
        };
        AgentTaskEvent Event(Guid taskId, AgentTaskEventType type, DateTime at) => new()
        {
            Id = Guid.NewGuid(), AgentTaskId = taskId, Type = type, At = at, Detail = type.ToString(),
        };
        AgentTaskLandNotification Note(Guid taskId, Guid eventId, string? snapshot, bool confirmed) => new()
        {
            Id = Guid.NewGuid(), TaskId = taskId, SourceEventId = eventId,
            Kind = LandNotificationKind.TaskCompletion, ReplyTo = AgentTaskReplyTo.Session,
            ParentSessionId = caller, Body = "rendered note", ContentDigest = "digest",
            CreatedAt = now, NextAttemptAt = now,
            State = confirmed ? LandNotificationState.Confirmed : LandNotificationState.Queued,
            CompletionSnapshotJson = snapshot,
            ConfirmedAt = confirmed ? blockedAt : null,
            ConfirmingPromptSequence = confirmed ? 7 : null,
        };

        var snapshotEvent = Event(bySnapshot, AgentTaskEventType.Blocked, blockedAt);
        var receiptEvent = Event(byReceipt, AgentTaskEventType.Blocked, blockedAt);
        var receiptReply = Event(byReceipt, AgentTaskEventType.Replied, repliedAt);
        var agedEvent = Event(aged, AgentTaskEventType.Completed, agedAt);
        var replacedBlocked = Event(replaced, AgentTaskEventType.Blocked, earlier);
        var replacedLater = Event(replaced, AgentTaskEventType.Completed, replacedAt);
        var priorEvent = Event(laterBlocked, AgentTaskEventType.Blocked, priorAt);
        var newerBlocked = Event(laterBlocked, AgentTaskEventType.Blocked, cancelAt);
        var malformedEvent = Event(malformed, AgentTaskEventType.Canceled, cancelAt);

        await using var db = rig.World.CreateContext();
        db.AddRange(
            Row(bySnapshot, AgentTaskStatus.Canceled, identical, cancelAt),
            Row(byReceipt, AgentTaskStatus.Canceled, identical, cancelAt, blockedAt),
            Row(aged, AgentTaskStatus.Succeeded, agedText, agedAt),
            Row(replaced, AgentTaskStatus.Canceled, replacedText, cancelAt),
            Row(unread, AgentTaskStatus.Canceled, "never read", cancelAt),
            Row(laterBlocked, AgentTaskStatus.Blocked, identical, cancelAt, priorAt),
            Row(malformed, AgentTaskStatus.Canceled, "malformed snapshot still owed", cancelAt));
        db.AddRange(snapshotEvent, receiptEvent, receiptReply, agedEvent, replacedBlocked, replacedLater,
            priorEvent, newerBlocked, malformedEvent);
        db.AddRange(
            Note(bySnapshot, snapshotEvent.Id, Snapshot(identical), confirmed: true),
            Note(aged, agedEvent.Id, Snapshot(agedText), confirmed: false),
            Note(replaced, replacedBlocked.Id, Snapshot(identical), confirmed: true),
            Note(laterBlocked, priorEvent.Id, Snapshot(identical), confirmed: true),
            Note(malformed, malformedEvent.Id, "not-json", confirmed: false));
        await db.SaveChangesAsync();

        var owed = await CallerWakeStore.OwedReports(db, cutoff, caller).Select(t => t.Id).ToListAsync();
        owed.ShouldContain(aged, "V-2");
        owed.ShouldContain(replaced, "V-3");
        owed.ShouldContain(unread, "V-4");
        owed.ShouldContain(laterBlocked, "V-5");
        owed.ShouldContain(malformed, "V-6");
        var stillOwed = new (string Name, Guid Id)[] { ("V-1 N", bySnapshot), ("V-1 P", byReceipt) }
            .Where(row => owed.Contains(row.Id)).Select(row => row.Name).ToArray();
        stillOwed.ShouldBeEmpty("confirmed identical cancels are not owed; still owed: " + string.Join(", ", stillOwed));
    }

    [Test]
    public async Task C2382_Wake_lists_recent_reports_oldest_first_and_counts_the_rest()
    {
        await using var rig = await C544DeliveryRig.CreateAsync(busy: false, postEvidenceSettleMs: 0);
        var caller = rig.World.CallerSessionId;
        var now = rig.World.Clock.GetUtcNow().UtcDateTime;
        AgentTask Row(DateTime completedAt)
        {
            var id = Guid.NewGuid();
            return new()
            {
                Id = id, RootTaskId = id, Kind = AgentTaskKind.Worker, Role = AgentTaskRole.Debug,
                Title = "Wake " + id.ToString()[..8], Goal = "Wake", WorkingDirectory = rig.World.CallerDirectory,
                Status = AgentTaskStatus.Succeeded, Result = "report " + id, ReplyTo = AgentTaskReplyTo.Session,
                ParentSessionId = caller, CreatedAt = completedAt.AddDays(-1), CompletedAt = completedAt,
            };
        }
        var edge = Row(now - TimeSpan.FromDays(7) + TimeSpan.FromMinutes(1));
        var middle = Enumerable.Range(0, 15).Select(k => Row(now - TimeSpan.FromDays(2) + TimeSpan.FromHours(k))).ToArray();
        var newest = Row(now - TimeSpan.FromMinutes(11));
        var agedEdge = Row(now - TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        var agedOld = Row(now - TimeSpan.FromDays(60));
        await using var db = rig.World.CreateContext();
        db.AgentTasks.AddRange(new[] { edge, newest, agedEdge, agedOld }.Concat(middle));
        await db.SaveChangesAsync();
        Guid[] expected = [edge.Id, .. middle.Select(t => t.Id)];

        Task<OwedReportPage> ListAsync()
        {
            var at = rig.World.Clock.GetUtcNow().UtcDateTime;
            return new CallerWakeStore(db).ListOwedReportsAsync(
                at - CallerWakeService.ReportInterval, at - CallerWakeService.ReportHorizon, caller, default);
        }
        async Task<int> AttentionCountAsync()
        {
            var groups = await new AttentionStore(db).ListOwedReportGroupsAsync(
                rig.World.Clock.GetUtcNow().UtcDateTime - CallerWakeService.ReportInterval, default);
            return groups.Single(g => g.SessionId == caller).Count;
        }

        var page = await ListAsync();
        page.Ids.ShouldBe(expected); // the 16 oldest in-horizon reports, edge row first
        page.Unlisted.ShouldBe(3, "newest beyond 16 plus both aged reports");
        var owed = await CallerWakeStore.OwedReports(db, now - CallerWakeService.ReportInterval, caller)
            .Select(t => t.Id).ToListAsync();
        owed.ShouldContain(agedOld.Id, "an aged report stays owed");
        owed.ShouldContain(agedEdge.Id, "an aged report stays owed");
        (await AttentionCountAsync()).ShouldBe(19, "the attention feed counts every unread report");

        var tasks = rig.World.Services.GetRequiredService<AgentTaskService>();
        foreach (var id in expected) await tasks.GetAsync(id, default, caller);
        rig.World.Clock.Advance(TimeSpan.FromMinutes(10));
        page = await ListAsync();
        page.Ids.ShouldBe([newest.Id]);
        page.Unlisted.ShouldBe(2);

        await tasks.GetAsync(newest.Id, default, caller);
        page = await ListAsync();
        page.Ids.ShouldBeEmpty();
        page.Unlisted.ShouldBe(0, "an empty listing counts nothing");
        (await AttentionCountAsync()).ShouldBe(2, "aged reports stay in the attention feed");
    }

    [Test]
    [Arguments(3)]
    [Arguments(0)]
    public async Task C2382_Hook_states_the_credential_rule_and_the_unlisted_count(int unlisted)
    {
        var checkout = C1514Support.RepoRoot();
        const string script = "scripts/hooks/orchestrator-caller-wake.mjs";
        using var settings = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(checkout, ".claude", "settings.json")));
        JsonElement? Registered(string hookEvent) => settings.RootElement.GetProperty("hooks").GetProperty(hookEvent)
            .EnumerateArray().SelectMany(entry => entry.GetProperty("hooks").EnumerateArray())
            .Where(h => h.TryGetProperty("args", out var args) && args.GetArrayLength() > 0
                && args[0].GetString()!.EndsWith(script, StringComparison.Ordinal)
                && h.TryGetProperty("asyncRewake", out var rewake) && rewake.ValueKind == JsonValueKind.True)
            .Select(h => (JsonElement?)h).FirstOrDefault();
        Registered("SessionStart").ShouldNotBeNull("SessionStart registers the caller wake with asyncRewake");
        var stop = Registered("Stop");
        stop.ShouldNotBeNull("Stop registers the caller wake with asyncRewake");

        var agentId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var generation = DateTime.UtcNow;
        var token = "c2382-secret-" + Guid.NewGuid().ToString("N");
        var idA = Guid.NewGuid();
        var idB = Guid.NewGuid();
        string? seenToken = null;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var app = builder.Build();
        app.MapPost("/api/orchestrators/{agentId:guid}/caller-wake", (HttpContext http) =>
        {
            seenToken = http.Request.Headers[AgentTaskEndpoints.TokenHeader].ToString();
            return Results.Json(new { reportTaskIds = new[] { idA, idB }, unlistedReportCount = unlisted, shortfall = 0, idle = true });
        });
        await app.StartAsync();

        var state = Path.Combine(Path.GetTempPath(), "c2382-hook-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("node")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(stop.Value.GetProperty("args")[0].GetString()!.Replace("${CLAUDE_PROJECT_DIR}", checkout));
        start.Environment["ANTIPHON_SESSION_ID"] = sessionId.ToString();
        start.Environment["ANTIPHON_SESSION_GENERATION"] = generation.ToString("O");
        start.Environment["ANTIPHON_ORCHESTRATOR"] = "1";
        start.Environment.Remove("ANTIPHON_TASK_ID");
        start.Environment["ANTIPHON_HOOK_STATE_DIR"] = state;
        start.Environment["ANTIPHON_AGENT_ID"] = agentId.ToString();
        start.Environment["ANTIPHON_TASK_TOKEN"] = token;
        start.Environment["ANTIPHON_API"] = app.Urls.Single();
        using var hook = Process.Start(start)!;
        try
        {
            await hook.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { hook_event_name = "Stop", session_id = sessionId }));
            hook.StandardInput.Close();
            var stderr = hook.StandardError.ReadToEndAsync();
            var stdout = hook.StandardOutput.ReadToEndAsync();
            await hook.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var nudge = await stderr;
            hook.ExitCode.ShouldBe(2, "Claude's native idle wake: " + nudge);
            var output = await stdout;
            output.ShouldBeEmpty();
            seenToken.ShouldBe(token, "the hook sent the credential, so the privacy check below is not vacuous");
            nudge.ShouldNotContain(token, Case.Sensitive, "the hook never prints the task credential");
            output.ShouldNotContain(token, Case.Sensitive);

            var lines = nudge.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
            var status = lines.Where(l => l.Contains(" delegate status ", StringComparison.Ordinal)).ToArray();
            status.Length.ShouldBe(2, nudge);
            status[0].TrimEnd().EndsWith(" delegate status " + idA, StringComparison.Ordinal).ShouldBeTrue(
                "each status command stands alone on its line: " + nudge);
            status[1].TrimEnd().EndsWith(" delegate status " + idB, StringComparison.Ordinal).ShouldBeTrue(
                "each status command stands alone on its line: " + nudge);
            var header = lines.Single(l => l.StartsWith("[Antiphon] ", StringComparison.Ordinal));
            header.ShouldContain("credential", Case.Insensitive, "the notice names the session credential");
            header.ShouldContain("does not clear", Case.Insensitive, "a fetch without the credential does not clear");
            var notListed = lines.Where(l => !l.Contains(" delegate status ", StringComparison.Ordinal)
                && l.Contains("not listed", StringComparison.Ordinal)).ToArray();
            if (unlisted > 0)
            {
                notListed.Length.ShouldBe(1, nudge);
                notListed[0].ShouldContain(unlisted + " more", Case.Sensitive);
            }
            else
            {
                notListed.ShouldBeEmpty(nudge);
            }
        }
        finally
        {
            if (!hook.HasExited) hook.Kill(entireProcessTree: true);
            await hook.WaitForExitAsync();
            if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        }
    }

    private static object[] WithheldShortfall(C544DeliveryRig rig, Guid agentId, Guid sessionId, long sequence,
        DateTime now, DateTime remindedAt)
    {
        var reminder = new SessionQueuedMessage
        {
            Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence,
            Origin = QueuedMessageOrigin.System, NoteHeader = KeepSixReminderText.NoteHeader,
            CreatedAt = remindedAt, Body = "Old shortfall", WithholdCount = 1,
            FirstWithheldAt = remindedAt, LastWithheldAt = remindedAt,
            LastWithholdReason = DialogDeliveryAdmission.AdoptedSession,
        };
        return
        [
            new KeepSixOrchestrator
            {
                AgentId = agentId, Enabled = true, Target = 6, EnabledAt = now.AddDays(-12),
                LastReminderEnqueuedAt = remindedAt, OutstandingMessageId = reminder.Id, UpdatedAt = now,
            },
            reminder,
            new Card
            {
                Id = Guid.NewGuid(), Identifier = "WAKE-" + sequence, Title = "Available work",
                BoardId = rig.World.Board.Id, BoardColumnId = rig.World.Card.BoardColumnId,
                Status = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now,
            },
        ];
    }
}
