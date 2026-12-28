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
/// CARD-2825. What Grok does with input during a turn, as measured with the real program (CARD-0355, CARD-0159): text and
/// one Enter become a row "#1" that goes out at the end of the turn, and nothing is written to the transcript until then.
/// Another Enter, on the empty box, sends that row at once and ends the turn as cancelled. The queue presses Enter again
/// after 7 s without a record, so it broke into the turn itself. Now "Now" types nothing into a running turn, and no
/// message gets another Enter on Grok's empty box. The screens are the recorded ones.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2825GrokRunningTurnTests
{
    private const string Body = "the message that somebody sends to the agent";
    private static readonly CancellationToken Ct = CancellationToken.None;

    public enum Way { Now, SendNow, Correction, WhenIdle }

    /// <summary>
    /// The transcript can say idle although a turn runs, because its record is late or was lost. Then the screen says it.
    /// The other way round the screen can miss it, and the transcript says it. A waiting message goes out after the turn.
    /// </summary>
    [Test, MatrixDataSource]
    public async Task C2825_A_running_turn_is_left_alone(
        [Matrix(Way.Now, Way.SendNow, Way.Correction)] Way way,
        [Matrix(false, true)] bool transcriptKnows)
    {
        await using var h = await CreateAsync();
        var grok = new Grok(h, running: true);
        if (transcriptKnows)
            await h.MarkWorkingAsync();
        var write = h.Now;

        var answer = await SendAsync(h, way);

        grok.Broken.ShouldBeFalse("nobody asked to end the turn");
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        if (way == Way.Now)
        {
            answer.ShouldContain("Nothing was sent");
            (await RowsAsync(h)).ShouldBeEmpty();
            return;
        }
        answer.ShouldContain("Grok cannot safely take input while working");
        answer.ShouldContain("stays in the queue and goes out at the end of the turn");
        var row = (await RowsAsync(h)).ShouldHaveSingleItem();
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 0));

        await grok.EndTurnAsync();
        await SweepAtAsync(h, write.AddMinutes(3));

        h.Adapter.SubmittedBodies.ShouldBe([row.Body]);
        (await RowsAsync(h)).Single().DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    /// <summary>
    /// A turn begins after the last look at the screen, or runs although the transcript says idle to a waiting message. Then the message is a row "#1" in Grok, and its record comes at the
    /// end of the turn. Until then nothing more is pressed or typed, and an always-on agent is not restarted.
    /// </summary>
    [Test]
    [Arguments(Way.Now, false)]
    [Arguments(Way.SendNow, false)]
    [Arguments(Way.WhenIdle, false)]
    [Arguments(Way.WhenIdle, true)]
    public async Task C2825_A_turn_that_nobody_saw_is_not_broken(Way way, bool runsAlready)
    {
        await using var h = await CreateAsync();
        var grok = new Grok(h, runsAlready) { TurnBeginsWithNextInput = true };
        var write = h.Now;

        var answer = await SendAsync(h, way);
        if (way == Way.Now)
            answer.ShouldBe("Grok began a turn at the moment of the sending. The message most likely waits in Grok and goes "
                + "out at the end of the turn. Do not send it again.");
        await SweepAtAsync(h, write.AddMinutes(3));
        await SweepAtAsync(h, write.AddMinutes(5));

        grok.Broken.ShouldBeFalse("an Enter on the empty box is \"send now\"");
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(1);
        h.Adapter.Inputs.Count(i => i.Contains(Body)).ShouldBe(1, "it waits in Grok already");
        h.Adapter.KillGenerationCalls.ShouldBeEmpty("the turn still runs");

        await grok.EndTurnAsync();
        await SweepAtAsync(h, write.AddMinutes(8));

        h.Adapter.Inputs.Count(i => i.Contains(Body)).ShouldBe(1);
        if (way != Way.Now)
            (await RowsAsync(h)).Single().DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
    }

    /// <summary>Grok shows one line of a message that waits there, so the screen need not show that it is ours.</summary>
    [Test]
    public async Task C2825_A_long_message_that_waits_in_Grok_is_not_typed_again()
    {
        await using var h = await CreateAsync();
        var grok = new Grok(h) { TurnBeginsWithNextInput = true, WidthOfWaitingRow = 20 };
        var write = h.Now;

        await SendAsync(h, Way.WhenIdle);
        await SweepAtAsync(h, write.AddMinutes(3));
        await SweepAtAsync(h, write.AddMinutes(20));

        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        await grok.EndTurnAsync();
        await SweepAtAsync(h, write.AddMinutes(23));
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        (await RowsAsync(h)).Single().DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
    }

    /// <summary>The terminal does not show the text, and an Esc against an overlay would cancel the turn.</summary>
    [Test]
    public async Task C2825_No_Esc_goes_into_a_turn_that_begins_at_that_moment()
    {
        await using var h = await CreateAsync();
        var grok = new Grok(h) { TurnBeginsWithNextInput = true };
        h.Adapter.EchoTypedInputToScreen = false;

        await SendAsync(h, Way.WhenIdle);

        h.Adapter.Inputs.ShouldBe([Body]);
        grok.Broken.ShouldBeFalse();
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>
    /// A turn begins at that moment, but Grok does not have the message: the text never appeared, or Grok took no Enter and
    /// the text stands in the box. The sender and the operator must hear that it is lost.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2825_Now_does_not_claim_that_a_lost_message_waits(bool shown)
    {
        await using var h = await CreateAsync();
        _ = new Grok(h) { TurnBeginsWithNextInput = true };
        h.Adapter.EchoTypedInputToScreen = shown;
        h.Adapter.SwallowSubmits = int.MaxValue;

        var answer = await SendAsync(h, Way.Now);

        answer.ShouldContain("could not be verified");
        answer.ShouldNotContain("waits in Grok");
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(shown ? 3 : 0);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty("the turn still runs");
        await using var db = BridgeQueueHarness.CreateContext();
        (await db.AgentIncidents.CountAsync(i => i.SessionId == h.SessionId)).ShouldBe(1);
        (await db.Alerts.CountAsync(a => a.SessionId == h.SessionId)).ShouldBe(1);
    }

    /// <summary>
    /// Grok hangs with the picture of a running turn. After an hour the message is parked and somebody hears of it. It is
    /// not typed again, and the session is not restarted, not even if the picture changes at that moment.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2825_A_turn_without_an_end_pages_after_an_hour(bool pictureChanges)
    {
        await using var h = await CreateAsync();
        var grok = new Grok(h, running: true) { Hung = true };
        var write = h.Now;
        await SendAsync(h, Way.WhenIdle);
        await SweepAtAsync(h, write.AddMinutes(55));
        (await PagesAsync(h)).ShouldBeEmpty();
        if (pictureChanges)
            grok.LooksIdleFrom = write.AddMinutes(62).AddSeconds(5);

        await SweepAtAsync(h, write.AddMinutes(62));
        await SweepAtAsync(h, write.AddMinutes(90));

        (await PagesAsync(h)).ShouldHaveSingleItem().ShouldContain("parked");
        var row = (await RowsAsync(h)).ShouldHaveSingleItem();
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 3));
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();

        await grok.EndTurnAsync();
        await grok.EndTurnAsync();
        await h.Queue.OnTurnEndAsync(h.SessionId, Ct);
        (await RowsAsync(h)).Single().DeliveryVerdict.ShouldBe(DeliveryVerdict.LateConfirmed);
        h.Adapter.Inputs.ShouldBe([Body, "\r"]);
    }

    /// <summary>An open question holds the turn, and the answer is asked for. It is text and one Enter, and no more.</summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2825_An_answer_to_an_open_question_goes_through(bool fromTask)
    {
        await using var h = await CreateAsync();
        var grok = new Grok(h, running: true) { QuestionOpen = true };
        await h.MarkWorkingAsync();
        var question = await h.InsertTranscriptEntryAsync(TranscriptKinds.ToolCall,
            toolName: GrokQuestionTool.AskUserQuestionName, toolUseId: "q-1");

        var answer = await FailureAsync(() => fromTask
            ? h.Queue.EnqueueDeliveringNowAsync(h.SessionId, Body, Ct, QueuedMessageOrigin.Delegation,
                new ExpectedOpenQuestion(h.SessionId, question, "q-1"))
            : ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.NoRow,
                () => h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.Now, Ct)));

        if (!fromTask)
            answer.ShouldBe("The answer to the open question was sent, but the transcript does not show it yet. "
                + "Do not send it again.");
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        h.Adapter.Inputs.Count(i => i == "\r").ShouldBe(1);
        grok.Broken.ShouldBeFalse();
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>Control. An idle Grok that swallowed the Enter still shows the message in its box and gets another one.</summary>
    [Test]
    [Arguments(Way.Now)]
    [Arguments(Way.WhenIdle)]
    public async Task C2825_A_swallowed_Enter_is_still_repeated(Way way)
    {
        await using var h = await CreateAsync();
        _ = new Grok(h);
        h.Adapter.SwallowSubmits = 1;

        await SendAsync(h, way);

        h.Adapter.Inputs.ShouldBe([Body, "\r", "\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
    }

    private static async Task<string> SendAsync(BridgeQueueHarness h, Way way)
    {
        var row = way switch
        {
            Way.SendNow => await h.SeedPendingMessageAsync(Body),
            Way.Correction => await h.SeedPendingMessageAsync(Body, origin: QueuedMessageOrigin.Delegation,
                conversationKey: MidTurnInterruptPolicy.ConversationKey(Guid.NewGuid(), Guid.NewGuid())),
            _ => Guid.Empty,
        };
        return await FailureAsync(() => way switch
        {
            Way.Now => ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.NoRow, async () =>
                ImmediateDeliveryAnswer.RequireTyped(await h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.Now, Ct))),
            Way.WhenIdle => h.Queue.EnqueueAsync(h.SessionId, Body, MessageSendMode.WhenIdle, Ct),
            _ => h.Queue.RequireSendNowAsync(h.SessionId, row, Ct),
        });
    }

    private static async Task<string> FailureAsync(Func<Task> send)
    {
        try
        {
            await send();
            return "";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static async Task<BridgeQueueHarness> CreateAsync()
    {
        var h = await BridgeQueueHarness.CreateAsync(new()
        {
            AlwaysOn = true,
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
        return h;
    }

    private static async Task SweepAtAsync(BridgeQueueHarness h, DateTime at)
    {
        if (at > h.Now)
            ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
        await h.Queue.FlushStrandedQueuesAsync(Ct);
    }

    private static async Task<List<SessionQueuedMessage>> RowsAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().Where(m => m.AgentSessionId == h.SessionId).ToListAsync();
    }

    private static async Task<List<string>> PagesAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.Alerts.AsNoTracking().Where(a => a.SessionId == h.SessionId).Select(a => a.Title).ToListAsync();
    }

    /// <summary>The measured behaviour of Grok over the fake terminal, drawn with the recorded frames of 1.0.41.</summary>
    private sealed class Grok
    {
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

        private readonly BridgeQueueHarness _h;
        private bool _running;

        public Grok(BridgeQueueHarness h, bool running = false)
        {
            _h = h;
            _running = running;
            h.Adapter.RenderedScreenIncludesComposer = true;
            h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = Draw();
            h.Adapter.BeforeInput = async (input, _) =>
            {
                if (TurnBeginsWithNextInput)
                    (TurnBeginsWithNextInput, _running) = (false, true);
                if (input == "\u001b" && _running)
                    Broken = true;
                if (Hung || input != "\r" || h.Adapter.ComposerText.Length > 0 || Waiting is null)
                    return;
                Broken = _running;
                await EndTurnAsync("cancelled");
            };
            h.Adapter.OnSubmitted = async text =>
            {
                if (QuestionOpen)
                    QuestionOpen = false;
                else if (_running)
                    Waiting = text;
                else
                    await BeginTurnAsync(text);
            };
        }

        public bool Broken { get; private set; }
        public bool QuestionOpen { get; set; }
        public bool Hung { get; init; }
        public DateTime LooksIdleFrom { get; set; } = DateTime.MaxValue;
        public bool TurnBeginsWithNextInput { get; set; }
        public string? Waiting { get; private set; }
        public int WidthOfWaitingRow { get; init; } = 100;

        public async Task EndTurnAsync(string reason = "end_turn")
        {
            _running = false;
            await _h.MarkIdleAsync(stopReason: reason);
            if (Waiting is not { } text)
                return;
            Waiting = null;
            await BeginTurnAsync(text);
        }

        private async Task BeginTurnAsync(string text)
        {
            _running = true;
            await _h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, text);
        }

        private string Draw()
        {
            var idle = _h.Now >= LooksIdleFrom;
            var rows = (_running && !idle ? Frames.Value.Running : Frames.Value.Idle).ToArray();
            var box = Array.FindLastIndex(rows, line => line.StartsWith("  \u2502 >"));
            var text = _h.Adapter.ComposerText;
            rows[box] = rows[box].Remove(6, text.Length).Insert(6, text);
            if (Waiting is null || idle)
                return string.Join('\n', rows);
            // The startup recording has the row there, with a blank line before the status row, and this last line.
            rows[box - 5] = $"    #1 {Waiting[..Math.Min(Waiting.Length, WidthOfWaitingRow)]}";
            rows[box - 4] = "";
            rows[box + 3] = "  Shift+Tab:mode  \u2502  Ctrl+;:queue  \u2502  Ctrl+x:shortcuts";
            return string.Join('\n', rows);
        }
    }
}
