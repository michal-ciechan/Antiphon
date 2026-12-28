using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-2835. A Grok in its turn draws its spinner several times a second, also during a silent command (measured with
/// 1.0.41: 25 readings in 10 s, and the counter of the terminal's output moved between every two). So a picture of a
/// running turn over a counter that does not move is a Grok that hangs. A message that was typed into it used to wait for
/// an hour, and the later ones behind it.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2835FrozenGrokTests
{
    private const string Body = "the message that somebody sends to the agent";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Test]
    public async Task C2835_A_frozen_Grok_is_restarted_and_the_message_is_parked()
    {
        await using var h = await CreateAsync();
        var typed = await TypeAsync(h);

        await SweepEachMinuteAsync(h, typed, from: 2, to: 6);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty("the first reading came at two minutes");
        (await PagesAsync(h)).ShouldBeEmpty();
        await SweepEachMinuteAsync(h, typed, from: 7, to: 9);

        h.Adapter.KillGenerationCalls.ShouldHaveSingleItem();
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 3));
        (await PagesAsync(h)).ShouldHaveSingleItem().ShouldContain("nothing confirms that it arrived");
        await using var db = BridgeQueueHarness.CreateContext();
        (await db.AgentIncidents.AsNoTracking().Where(i => i.AgentId == h.AgentId).OrderBy(i => i.CreatedAt).Select(i => i.Message)
            .ToListAsync()).Last().ShouldEndWith("Restarting the session: it shows a running turn, but its terminal has printed "
                + "nothing for 5 minutes.");
    }

    public enum Life { CounterMoves, RunnerAway, HostAway, NoReadingForAWhile, NewProcess, IdlePicture }

    /// <summary>Four minutes, one event, four minutes. Together they are long enough, but the count starts again.</summary>
    [Test, MatrixDataSource]
    public async Task C2835_A_sign_of_life_starts_the_count_again([Matrix] Life life)
    {
        await using var h = await CreateAsync();
        var typed = await TypeAsync(h);
        await SweepEachMinuteAsync(h, typed, from: 2, to: 6);
        var draw = h.Adapter.BeforeRenderedSnapshot;
        var next = 7;

        switch (life)
        {
            case Life.CounterMoves:
                await h.Runtime.ObserveOutputAsync(h.SessionId, h.Runtime.GetDeltaSequenceOrDefault(h.SessionId) + 1, "x", Ct);
                break;
            case Life.RunnerAway:
                h.Adapter.BeforeRenderedSnapshot = () => throw new InvalidOperationException("the runner is away");
                break;
            case Life.HostAway:
                h.Runtime.SetTestPending(h.SessionId, "pty_host_unreachable");
                break;
            case Life.NoReadingForAWhile:
                next = 10;
                break;
            case Life.NewProcess:
                await using (var db = BridgeQueueHarness.CreateContext())
                {
                    var started = h.Now;
                    await db.AgentSessions.Where(s => s.Id == h.SessionId)
                        .ExecuteUpdateAsync(u => u.SetProperty(s => s.StartedAt, started));
                    await db.SessionQueuedMessages.Where(m => m.AgentSessionId == h.SessionId)
                        .ExecuteUpdateAsync(u => u.SetProperty(m => m.LastDeliveryGeneration, SessionGeneration.Normalize(started)));
                }
                break;
            case Life.IdlePicture:
                h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = "a picture of something else";
                break;
        }
        await SweepEachMinuteAsync(h, typed, from: next, to: next);
        h.Adapter.BeforeRenderedSnapshot = draw;
        h.Runtime.SetTestPending(h.SessionId, null);
        await SweepEachMinuteAsync(h, typed, from: next + 1, to: next + 4);

        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        (await PagesAsync(h)).ShouldBeEmpty();
        var generation = (await RowAsync(h)).LastDeliveryGeneration;

        await SweepEachMinuteAsync(h, typed, from: next + 5, to: next + 7);
        h.Adapter.KillGenerationCalls.ShouldHaveSingleItem("the count did start again");
        (await RowAsync(h)).LastDeliveryGeneration.ShouldBe(generation);
    }

    public enum LastMoment { Output, Record, HostAway }

    /// <summary>The queue looks for a late record for 20 s before it gives up. A sign of life in that time saves the session.</summary>
    [Test, MatrixDataSource]
    public async Task C2835_The_last_moment_can_prevent_the_restart([Matrix] LastMoment sign)
    {
        await using var h = await CreateAsync();
        var typed = await TypeAsync(h);
        await SweepEachMinuteAsync(h, typed, from: 2, to: 6);
        // The parked row is saved right before that wait.
        var clock = (SkippingTimeProvider)h.Clock;
        var given = false;
        LookIn(1);
        void LookIn(int seconds) => _ = clock.At(clock.GetUtcNow().AddSeconds(seconds), async () =>
        {
            if ((await RowAsync(h)).DeliveryAttempts < 3)
            {
                LookIn(1);
                return;
            }
            given = true;
            if (sign == LastMoment.Output)
                await h.Runtime.ObserveOutputAsync(h.SessionId, h.Runtime.GetDeltaSequenceOrDefault(h.SessionId) + 1, "x", Ct);
            else if (sign == LastMoment.Record)
                await h.MarkWorkingAsync();
            else
                h.Runtime.SetTestPending(h.SessionId, "pty_host_unreachable");
        });

        await SweepEachMinuteAsync(h, typed, from: 7, to: 8);
        given.ShouldBeTrue();

        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await RowAsync(h)).DeliveryAttempts.ShouldBe(3);
        (await PagesAsync(h)).ShouldHaveSingleItem();
    }

    /// <summary>A long turn that prints nothing but the spinner. The page after an hour stays.</summary>
    [Test]
    public async Task C2835_A_Grok_that_draws_is_never_restarted()
    {
        await using var h = await CreateAsync();
        var typed = await TypeAsync(h);

        for (var minute = 2; minute <= 62; minute++)
        {
            if (minute < 60)
                (await PagesAsync(h)).ShouldBeEmpty();
            await h.Runtime.ObserveOutputAsync(h.SessionId, h.Runtime.GetDeltaSequenceOrDefault(h.SessionId) + 1, "x", Ct);
            await SweepEachMinuteAsync(h, typed, minute, minute);
        }

        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await PagesAsync(h)).ShouldHaveSingleItem();
    }

    /// <summary>The counter of a herdr pane does not have this meaning, and nobody restarts an agent that is not always on.</summary>
    [Test]
    [Arguments(true, SessionBackend.Herdr)]
    [Arguments(false, SessionBackend.PtyHost)]
    public async Task C2835_Other_sessions_wait_as_before(bool alwaysOn, SessionBackend backend)
    {
        await using var h = await CreateAsync(alwaysOn);
        await using (var db = BridgeQueueHarness.CreateContext())
            await db.AgentSessions.Where(s => s.Id == h.SessionId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.SessionBackend, backend));
        var typed = await TypeAsync(h);

        await SweepEachMinuteAsync(h, typed, from: 2, to: 12);

        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await PagesAsync(h)).ShouldBeEmpty();
        (await RowAsync(h)).DeliveryAttempts.ShouldBe(1);
    }

    // The message leaves the box, a turn begins to show, and then Grok stops.
    private static async Task<DateTime> TypeAsync(BridgeQueueHarness h)
    {
        var typed = h.Now;
        await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, Ct, QueuedMessageOrigin.Delegation);
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        return typed;
    }

    private static async Task SweepEachMinuteAsync(BridgeQueueHarness h, DateTime typed, int from, int to)
    {
        for (var minute = from; minute <= to; minute++)
        {
            var at = typed.AddMinutes(minute);
            if (at > h.Now)
                ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
            await h.Queue.FlushStrandedQueuesAsync(Ct);
        }
    }

    private static async Task<BridgeQueueHarness> CreateAsync(bool alwaysOn = true)
    {
        var h = await BridgeQueueHarness.CreateAsync(new()
        {
            AlwaysOn = alwaysOn,
            TimeProvider = QueueTestClock.SkippingDelays(),
            ConfigureDeliveryVerification = v =>
            {
                v.PollIntervalMs = 500;
                v.TranscriptConfirmTimeoutSeconds = 30;
                v.ReEnterIntervalSeconds = 7;
                v.PostFailureConfirmGraceSeconds = 20;
            },
        });
        await using var db = BridgeQueueHarness.CreateContext();
        await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
            .SetProperty(s => s.AgentKind, AgentKind.Grok)
            .SetProperty(s => s.GrokRulesState, GrokRulesState.Ready));
        await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        var (idle, running) = Frames.Value;
        h.Adapter.OnSubmitted = _ => Task.CompletedTask;
        h.Adapter.RenderedScreenIncludesComposer = true;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            var rows = (h.Adapter.Inputs.Contains("\r") ? running : idle).ToArray();
            var box = Array.FindLastIndex(rows, line => line.StartsWith("  \u2502 >"));
            var text = h.Adapter.ComposerText;
            rows[box] = rows[box].Remove(6, text.Length).Insert(6, text);
            h.Adapter.RenderedScreenOverride = string.Join('\n', rows);
        };
        return h;
    }

    // The recorded frames of 1.0.41.
    private static readonly Lazy<(string[] Idle, string[] Running)> Frames = new(() =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "AGENTS.md")))
            root = root.Parent;
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "tests", "Antiphon.Tests",
            "Agents", "Fixtures", "card0778", "startup-frames.json")));
        var frames = json.RootElement.GetProperty("captures").GetProperty("idle-20260930173209-21944bcbd833")
            .GetProperty("checkpoints").EnumerateArray().Select(c => c.GetProperty("screen").GetString()!.Split('\n')).ToList();
        return (frames[16], frames.First(f => f.Any(line => line.Contains("[stop]"))));
    });

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }

    private static async Task<List<string>> PagesAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.Alerts.AsNoTracking().Where(a => a.SessionId == h.SessionId).Select(a => a.Title).ToListAsync();
    }
}
