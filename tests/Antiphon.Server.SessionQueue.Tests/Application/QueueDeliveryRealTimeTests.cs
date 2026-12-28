using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0745. The other queue tests skip the queue's delays. These walk the main path on the real clock: each wait really
/// takes its time, and a second thread works or waits beside it. They measure only the least time, so that a slow machine
/// does not break them.
/// </summary>
[Category("Integration")]
[Category("Slow")]
[NotInParallel("MessageQueue")]
public sealed class QueueDeliveryRealTimeTests
{
    private const string Body = "a message on the real clock";

    [Test]
    public async Task A_swallowed_Enter_is_repeated_after_the_interval_while_a_second_sender_waits()
    {
        await using var h = await CreateAsync(v => (v.TranscriptConfirmTimeoutSeconds, v.ReEnterIntervalSeconds) = (30, 2));
        h.Adapter.SwallowSubmits = 1;
        var enters = new List<TimeSpan>();
        var watch = Stopwatch.StartNew();
        Task? second = null;
        h.Adapter.ConditionalInputWritten = input =>
        {
            if (input.Input != "\r") return;
            enters.Add(watch.Elapsed);
            second ??= Task.Run(() => h.Queue.EnqueueAsync(h.SessionId, "the second sender", MessageSendMode.Now, default));
        };

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.Now, default);
        await second!;

        h.Adapter.Inputs.ShouldBe([Body, "\r", "\r", "the second sender", "\r"]);
        (enters[1] - enters[0]).ShouldBeGreaterThan(TimeSpan.FromSeconds(1.9));
    }

    [Test]
    public async Task A_record_that_another_thread_writes_after_the_deadline_saves_the_session()
    {
        await using var h = await CreateAsync(v => (v.TranscriptConfirmTimeoutSeconds, v.PostFailureConfirmGraceSeconds) = (1, 30));
        Task? record = null;
        h.Adapter.OnSubmitted = body =>
        {
            record = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3));
                await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, body);
            });
            return Task.CompletedTask;
        };

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, default);

        record!.IsCompletedSuccessfully.ShouldBeTrue("the queue waited for the record");
        h.Adapter.Killed.ShouldBeFalse();
        (await StatusAsync(h)).ShouldBe(QueuedMessageStatus.Sent);
    }

    [Test]
    public async Task A_session_that_records_nothing_is_restarted_after_both_windows()
    {
        await using var h = await CreateAsync(v => (v.TranscriptConfirmTimeoutSeconds, v.PostFailureConfirmGraceSeconds) = (2, 2));
        h.Adapter.SwallowSubmits = int.MaxValue;
        var watch = Stopwatch.StartNew();

        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, default);

        watch.Elapsed.ShouldBeGreaterThan(TimeSpan.FromSeconds(3.9));
        h.Adapter.Killed.ShouldBeTrue();
        (await StatusAsync(h)).ShouldBe(QueuedMessageStatus.Pending);
    }

    private static async Task<QueuedMessageStatus> StatusAsync(BridgeQueueHarness h)
    {
        await using var db = h.CreateObserverContext();
        return (await db.SessionQueuedMessages.SingleAsync(m => m.AgentSessionId == h.SessionId)).Status;
    }

    private static async Task<BridgeQueueHarness> CreateAsync(Action<DeliveryVerificationSettings> configure)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new() { AlwaysOn = true, ConfigureDeliveryVerification = configure });
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }
}
