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
/// CARD-2836. Without a transcript record the queue presses Enter again after 7 s and 14 s, and once more in later
/// passes. If the message did arrive and its turn opens an approval before the record is there, that Enter chooses in it.
/// A swallowed Enter must still be made good. The two differ by what stands from the message to the end of the screen: after a
/// swallowed Enter that is the box, as before the Enter.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
[Category("Slow")]
public class C2836RepeatedEnterTests
{
    private const string Body = "the message that the queue delivers to the agent";
    private const string Lines = "line one of the message to the agent\nline two\nline three";
    private const string Paragraphs = "the first paragraph of the message\n\nthe second one";
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>
    /// The message stands in the conversation above the dialog, as in the real programs. Nobody presses a key there, the
    /// session lives on, and the operator hears of it. The record may come at any time.
    /// </summary>
    [Test, MatrixDataSource]
    public async Task C2836_A_dialog_of_the_messages_own_turn_gets_no_Enter(
        [Matrix(AgentKind.ClaudeCode, AgentKind.Codex, AgentKind.Grok)] AgentKind kind,
        [Matrix(MessageSendMode.WhenIdle, MessageSendMode.Now)] MessageSendMode mode,
        [Matrix(true, false)] bool earlierTurn)
    {
        await using var h = await CreateAsync(kind, earlierTurn);
        h.Adapter.OnSubmitted = _ => ShowDialog(h, kind, framed: mode == MessageSendMode.WhenIdle);
        var write = h.Now;

        var answer = await SendAsync(h, mode);

        Enters(h).ShouldBe(1);
        if (kind == AgentKind.ClaudeCode && mode == MessageSendMode.Now && !earlierTurn)
            return; // The changed screen was enough to report it as sent, and there is no row.
        if (mode == MessageSendMode.Now)
            answer.ShouldContain("Do not send it again");
        await SweepAtAsync(h, write.AddMinutes(3));
        await SweepAtAsync(h, write.AddMinutes(12));
        await SweepAtAsync(h, write.AddMinutes(14));

        Enters(h).ShouldBe(1, "each more would choose in the dialog");
        h.Adapter.Inputs.Count(i => i.Contains(Body)).ShouldBe(1);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty("a terminal that shows a dialog does not hang");
        var row = await RowAsync(h);
        if (kind != AgentKind.ClaudeCode && row.DeliveryVerdict != DeliveryVerdict.Delivered)
        {
            (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 3));
            (await PagesAsync(h)).ShouldBe(1);
        }

        await h.InsertTranscriptEntryAsync(TranscriptKinds.UserPrompt, Body, timestamp: h.Now);
        await h.InsertTranscriptEntryAsync(TranscriptKinds.TurnEnd, stopReason: "end_turn");
        await h.Queue.OnTurnEndAsync(h.SessionId, Ct);
        (await RowAsync(h)).Status.ShouldBe(QueuedMessageStatus.Sent);
        h.Adapter.Inputs.Count(i => i.Contains(Body)).ShouldBe(1);
    }

    /// <summary>Until the message is parked, nothing says that it is, or that somebody was typing.</summary>
    [Test]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2836_The_incident_names_the_missing_box(AgentKind kind)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.OnSubmitted = _ => ShowDialog(h, kind);

        await SendAsync(h, MessageSendMode.WhenIdle);

        var incident = (await IncidentsAsync(h)).ShouldHaveSingleItem();
        incident.ShouldContain("shows no input box");
        incident.ShouldNotContain("PARKED");
        incident.ShouldNotContain("typing");
        var row = await RowAsync(h);
        (row.Status, row.DeliveryAttempts).ShouldBe((QueuedMessageStatus.Pending, 1));
        (await PagesAsync(h)).ShouldBe(0);
    }

    /// <summary>The terminal took the second or the third Enter, and only then the dialog opened.</summary>
    [Test, MatrixDataSource]
    public async Task C2836_A_dialog_after_a_repeated_Enter_ends_the_repeats(
        [Matrix(AgentKind.Codex, AgentKind.Grok)] AgentKind kind, [Matrix(1, 2)] int swallowed)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = swallowed;
        h.Adapter.OnSubmitted = _ => ShowDialog(h, kind);
        var write = h.Now;

        await SendAsync(h, MessageSendMode.WhenIdle);
        await SweepAtAsync(h, write.AddMinutes(3));

        Enters(h).ShouldBe(swallowed + 1);
        h.Adapter.SubmittedBodies.ShouldBe([Body]);
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
    }

    /// <summary>
    /// The box is an ordinary one, whatever its reader makes of it: Grok draws several lines in several rows, Codex adds a
    /// note under the box or starts its tools, and the conversation above moves.
    /// </summary>
    [Test]
    [Arguments(AgentKind.ClaudeCode, Body, Change.None)]
    [Arguments(AgentKind.ClaudeCode, Lines, Change.None)]
    [Arguments(AgentKind.Codex, Body, Change.None)]
    [Arguments(AgentKind.Codex, Lines, Change.None)]
    [Arguments(AgentKind.Codex, Body, Change.Above)]
    [Arguments(AgentKind.Codex, Lines, Change.Above)]
    [Arguments(AgentKind.Codex, Body, Change.Below)]
    [Arguments(AgentKind.Codex, Paragraphs, Change.Below)]
    [Arguments(AgentKind.Grok, Body, Change.None)]
    [Arguments(AgentKind.Grok, Lines, Change.None)]
    [Arguments(AgentKind.Grok, Body, Change.Above)]
    [Arguments(AgentKind.Grok, Lines, Change.Above)]
    public async Task C2836_A_swallowed_Enter_is_repeated(AgentKind kind, string body, Change change)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = 2;
        var draw = h.Adapter.BeforeRenderedSnapshot;
        if (change != Change.None)
            h.Adapter.BeforeRenderedSnapshot = () =>
            {
                draw!();
                if (!h.Adapter.Inputs.Contains("\r")) return;
                h.Adapter.RenderedScreenOverride = change == Change.Above
                    ? "  Starting MCP servers (1/2): node_repl (1s \u2022 esc to interrupt)\n" + h.Adapter.RenderedScreenOverride
                    : h.Adapter.RenderedScreenOverride + new string(' ', 60) + "\u26a0 1 warning \u00b7 f2 to view";
            };

        await SendAsync(h, MessageSendMode.WhenIdle, body);

        Enters(h).ShouldBe(3);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    /// <summary>
    /// A real Grok 1.0.41 with a message in its box, as recorded. After each swallowed Enter something else around the box
    /// is new: the time in the status row, the model or the limit in the border below the message, or the row of hints.
    /// All of these texts are from recordings. The message still stands in the box, so it gets its three Enters, and later
    /// one more without a second copy.
    /// </summary>
    [Test]
    [Arguments("status")]
    [Arguments("border")]
    [Arguments("hints")]
    [Arguments("everything")]
    public async Task C2836_A_recorded_Grok_that_redraws_around_its_box_gets_its_repeats(string changed)
    {
        await using var h = await CreateAsync(AgentKind.Grok, earlierTurn: false, alwaysOn: false);
        var (idle, typed, message) = RecordedGrok.Value;
        h.Adapter.SwallowSubmits = 3;
        h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = Draw();
        var write = h.Now;

        await h.Queue.EnqueueAsync(h.SessionId, message, MessageSendMode.WhenIdle, Ct, origin: QueuedMessageOrigin.Delegation);

        Enters(h).ShouldBe(3);
        h.Adapter.SubmittedBodies.ShouldBeEmpty();
        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict).ShouldBe((QueuedMessageStatus.Pending, DeliveryVerdict.NoSubmitOutput));

        await SweepAtAsync(h, write.AddMinutes(3));

        Enters(h).ShouldBe(4);
        h.Adapter.Inputs.Count(i => i.Contains(message)).ShouldBe(1);
        h.Adapter.SubmittedBodies.ShouldBe([message]);

        string Draw()
        {
            if (h.Adapter.ComposerText.Length == 0) return string.Join('\n', idle);
            var rows = typed.ToArray();
            var box = Array.FindLastIndex(rows, line => line.Contains(message));
            var enters = Enters(h);
            if (enters == 0) return string.Join('\n', rows);
            if (changed is "status" or "everything")
                rows[box - 3] = $"    - Starting session\u2026 {enters}.5s";
            if (changed is "border" or "everything")
                rows[box + 1] = $"  \u2570{new string('\u2500', 55)} Weekly limit left: {7 - enters}% \u00b7 Grok 4.7 (high) \u00b7 always-approve \u2500\u256f";
            if (changed is "hints" or "everything")
                rows[box + 3] = "  Shift+Tab:mode  \u2502  Ctrl+c:cancel  \u2502  Ctrl+x:shortcuts";
            return string.Join('\n', rows);
        }
    }

    /// <summary>
    /// The server ended during the wait for the record. The attempt has no result, and the screen of before the Enter is
    /// not known any more.
    /// </summary>
    [Test]
    [Arguments(AgentKind.Codex, false)]
    [Arguments(AgentKind.Codex, true)]
    [Arguments(AgentKind.Grok, true)]
    public async Task C2836_A_later_pass_presses_nothing_in_a_dialog(AgentKind kind, bool pending)
    {
        await using var h = await CreateAsync(kind);
        await ShowDialog(h, kind);
        var typed = h.Now.AddMinutes(-3);
        await h.SeedPendingMessageAsync(Body, deliveryAttempts: 1, baselineSequence: 2, lastDeliveryStartedAt: typed,
            status: pending ? QueuedMessageStatus.Pending : QueuedMessageStatus.Sent);

        await SweepAtAsync(h, typed.AddMinutes(4));
        await SweepAtAsync(h, typed.AddMinutes(6));

        h.Adapter.Inputs.ShouldBeEmpty();
        (await RowAsync(h)).DeliveryAttempts.ShouldBe(1);
        await SweepAtAsync(h, typed.AddMinutes(14)); // Ten minutes after the start of the server.
        h.Adapter.Inputs.ShouldBeEmpty();
        h.Adapter.KillGenerationCalls.ShouldBeEmpty();
        (await RowAsync(h)).DeliveryAttempts.ShouldBe(3);
        (await PagesAsync(h)).ShouldBe(1);
    }

    /// <summary>All three Enters were swallowed, and no restart follows. A later pass still presses it, on one row and on several.</summary>
    [Test]
    [Arguments(AgentKind.Codex, Body)]
    [Arguments(AgentKind.Codex, Lines)]
    [Arguments(AgentKind.Codex, Paragraphs)]
    [Arguments(AgentKind.Grok, Body)]
    [Arguments(AgentKind.Grok, Lines)]
    public async Task C2836_A_later_pass_still_presses_a_swallowed_Enter(AgentKind kind, string body)
    {
        await using var h = await CreateAsync(kind, alwaysOn: false);
        h.Adapter.SwallowSubmits = 3;
        var write = h.Now;
        await h.Queue.EnqueueAsync(h.SessionId, body, MessageSendMode.WhenIdle, Ct, QueuedMessageOrigin.Delegation);
        Enters(h).ShouldBe(3);

        await SweepAtAsync(h, write.AddMinutes(3));

        Enters(h).ShouldBe(4);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    /// <summary>The server ended between the text and the Enter, or before the result. "Send now" can finish it too.</summary>
    [Test]
    [Arguments(AgentKind.Codex, Paragraphs, false)]
    [Arguments(AgentKind.Codex, Paragraphs, true)]
    [Arguments(AgentKind.Codex, Lines, true)]
    [Arguments(AgentKind.Grok, Lines, true)]
    public async Task C2836_A_message_that_stands_in_the_box_is_submitted(AgentKind kind, string body, bool sendNow)
    {
        await using var h = await CreateAsync(kind, alwaysOn: false);
        h.Adapter.PrimeComposer(body);
        var typed = h.Now.AddMinutes(-3);
        var id = await h.SeedPendingMessageAsync(body, deliveryAttempts: 1, baselineSequence: 2, lastDeliveryStartedAt: typed,
            origin: QueuedMessageOrigin.Delegation, status: sendNow ? QueuedMessageStatus.Pending : QueuedMessageStatus.Sent);

        if (sendNow)
            await h.Queue.SendNowAsync(h.SessionId, id, Ct);
        else
            await SweepAtAsync(h, h.Now);

        h.Adapter.Inputs.ShouldBe(["\r"]);
        h.Adapter.SubmittedBodies.ShouldBe([body]);
        (await RowAsync(h)).DeliveryVerdict.ShouldBe(DeliveryVerdict.Delivered);
    }

    /// <summary>The message waits in Grok as "#1" directly above the empty box. From it to the end the screen reads as before.</summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task C2836_A_message_that_waits_above_an_empty_box_gets_no_Enter(bool laterPass)
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        h.Adapter.OnSubmitted = _ => Wait();
        if (!laterPass)
        {
            await SendAsync(h, MessageSendMode.WhenIdle);
            Enters(h).ShouldBe(1);
            return;
        }
        await Wait();
        var typed = h.Now.AddMinutes(-3);
        await h.SeedPendingMessageAsync(Body, deliveryAttempts: 1, baselineSequence: 2, lastDeliveryStartedAt: typed);

        await SweepAtAsync(h, typed.AddMinutes(4));
        await SweepAtAsync(h, typed.AddMinutes(14));

        h.Adapter.Inputs.ShouldBeEmpty();
        (await PagesAsync(h)).ShouldBe(1);

        Task Wait()
        {
            h.Adapter.BeforeRenderedSnapshot = null;
            h.Adapter.RenderedScreenOverride = $"  #1 {Body}\n" + Box(AgentKind.Grok, "").Replace('>', '\u276f');
            return Task.CompletedTask;
        }
    }

    /// <summary>The message has scrolled away. The last option of a dialog, in a frame like that of the box, is no draft.</summary>
    [Test]
    public async Task C2836_A_framed_dialog_without_the_message_gets_no_Enter()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        await ShowDialog(h, AgentKind.Grok);
        h.Adapter.RenderedScreenOverride = h.Adapter.RenderedScreenOverride!.Replace(Body, "a summary");
        var typed = h.Now.AddMinutes(-3);
        await h.SeedPendingMessageAsync(Body, deliveryAttempts: 1, baselineSequence: 2, lastDeliveryStartedAt: typed);

        await SweepAtAsync(h, typed.AddMinutes(4));

        h.Adapter.Inputs.ShouldBeEmpty();
    }

    /// <summary>A later pass looks several times before it presses Enter. The dialog can open between any two of these looks.</summary>
    [Test, MatrixDataSource]
    public async Task C2836_No_Enter_follows_a_look_at_a_dialog(
        [Matrix(AgentKind.Codex, AgentKind.Grok)] AgentKind kind, [Matrix(1, 2, 3, 4, 5, 6)] int looks)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.PrimeComposer(Body);
        var draw = h.Adapter.BeforeRenderedSnapshot!;
        var seen = false;
        h.Adapter.BeforeRenderedSnapshot = () =>
        {
            draw();
            if (looks-- > 0) return;
            ShowDialog(h, kind);
            seen = true;
        };
        var typed = h.Now.AddMinutes(-3);
        await h.SeedPendingMessageAsync(Body, deliveryAttempts: 1, baselineSequence: 2, lastDeliveryStartedAt: typed);
        h.Adapter.BeforeInput = (_, _) =>
        {
            seen.ShouldBeFalse();
            return Task.CompletedTask;
        };

        await SweepAtAsync(h, typed.AddMinutes(4));

        if (seen)
            h.Adapter.Inputs.Count.ShouldBeLessThanOrEqualTo(1);
        else
            h.Adapter.Inputs.ShouldNotBeEmpty();
    }

    /// <summary>
    /// Without a transcript the vanished message is the only sign of its arrival, and it counts as before. Otherwise every
    /// message of a session whose transcript was never found would be parked.
    /// </summary>
    [Test]
    [Arguments(AgentKind.Codex)]
    [Arguments(AgentKind.Grok)]
    public async Task C2836_Without_a_transcript_a_message_that_left_the_screen_is_sent(AgentKind kind)
    {
        await using var h = await CreateAsync(kind, earlierTurn: false);
        h.Adapter.OnSubmitted = async _ =>
        {
            await ShowDialog(h, kind);
            h.Adapter.RenderedScreenOverride = h.Adapter.RenderedScreenOverride!.Replace(Body, "a summary");
        };

        await SendAsync(h, MessageSendMode.WhenIdle);

        Enters(h).ShouldBe(1);
        var row = await RowAsync(h);
        (row.Status, row.DeliveryVerdict).ShouldBe((QueuedMessageStatus.Sent, DeliveryVerdict.Delivered));
    }

    /// <summary>A short message can also stand in a line that the dialog leaves on the screen, here the last one.</summary>
    [Test]
    public async Task C2836_A_word_of_the_footer_is_not_the_message_in_the_box()
    {
        await using var h = await CreateAsync(AgentKind.Grok);
        h.Adapter.OnSubmitted = _ => ShowDialog(h, AgentKind.Grok);

        await SendAsync(h, MessageSendMode.WhenIdle, "shortcuts");

        Enters(h).ShouldBe(1);
    }

    /// <summary>A terminal that takes no Enter still shows the message in its box. It hangs, and an always-on agent is restarted.</summary>
    [Test, MatrixDataSource]
    public async Task C2836_A_terminal_that_takes_no_Enter_is_still_found(
        [Matrix(AgentKind.Codex, AgentKind.Grok)] AgentKind kind, [Matrix(Body, Lines)] string body)
    {
        await using var h = await CreateAsync(kind);
        h.Adapter.SwallowSubmits = int.MaxValue;

        await SendAsync(h, MessageSendMode.WhenIdle, body);

        Enters(h).ShouldBe(3);
        h.Adapter.KillGenerationCalls.ShouldHaveSingleItem();
    }

    public enum Change { None, Above, Below }

    // The same Grok before and after the queue's probe message was typed (CARD-0778).
    private static readonly Lazy<(string[] Idle, string[] Typed, string Message)> RecordedGrok = new(() =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "AGENTS.md")))
            root = root.Parent;
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(root.FullName, "tests", "Antiphon.Tests",
            "Agents", "Fixtures", "card0778", "startup-frames.json")));
        var frames = json.RootElement.GetProperty("captures").GetProperty("idle-20260930173209-21944bcbd833")
            .GetProperty("checkpoints").EnumerateArray().ToDictionary(c => c.GetProperty("afterChunk").GetInt32(),
                c => c.GetProperty("screen").GetString()!.Split('\n'));
        var prompt = frames[54].Last(line => line.StartsWith("  \u2502 > ", StringComparison.Ordinal));
        return (frames[48], frames[54], prompt[6..prompt.LastIndexOf('\u2502')].Trim());
    });

    private static int Enters(BridgeQueueHarness h) => h.Adapter.Inputs.Count(i => i == "\r");

    private static Task ShowDialog(BridgeQueueHarness h, AgentKind kind, bool framed = true)
    {
        h.Adapter.BeforeRenderedSnapshot = null;
        h.Adapter.RenderedScreenIncludesComposer = true;
        h.Adapter.RenderedScreenOverride = kind switch
        {
            AgentKind.ClaudeCode => ClaudeDialogFixture.CapturedPermissionFrame,
            AgentKind.Codex => $"\n\n\u203a {Body}\n\n\n  Would you like to run the following command?\n\n  $ git push\n\n"
                + "\u203a 1. Yes, proceed (y)\n  2. No (esc)\n\n  Press enter to confirm or esc to cancel",
            AgentKind.Grok when !framed => $"\n  \u2502 \u276f {Body} \u2502\n\n  Which way?\n  1. left\n  2. right\n  Enter:select\n",
            // The last option is the chosen one, in a frame like that of the box.
            _ => $"\n  \u276f {Body}\n\n  \u256d\u2500\u2500\u2500\u2500\u256e\n  \u2502 Run git push?\n  \u2502   1. Yes \u2502\n"
                + "  \u2502 \u276f 2. No \u2502\n  \u2570\u2500\u2500\u2500\u2500\u256f\n\n  Shift+Tab:mode  \u2502  Ctrl+x:shortcuts",
        };
        return Task.CompletedTask;
    }

    private static async Task<string> SendAsync(BridgeQueueHarness h, MessageSendMode mode, string body = Body)
    {
        try
        {
            await ImmediateDeliveryAnswer.ForAsync(ImmediateDeliveryAnswer.NoRow,
                () => h.Queue.EnqueueAsync(h.SessionId, body, mode, Ct));
            return "";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static async Task<BridgeQueueHarness> CreateAsync(AgentKind kind, bool earlierTurn = true, bool alwaysOn = true)
    {
        var h = await ClaudeDialogFixture.CreateBridgeAsync(new()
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
        if (kind != AgentKind.ClaudeCode)
        {
            h.Adapter.DialogGuardEnabled = h.Adapter.ClaudeComposerChrome = false;
            h.Adapter.RenderedScreenIncludesComposer = true;
            h.Adapter.BeforeRenderedSnapshot = () => h.Adapter.RenderedScreenOverride = Box(kind, h.Adapter.ComposerText);
            await using var db = BridgeQueueHarness.CreateContext();
            await db.AgentSessions.Where(s => s.Id == h.SessionId).ExecuteUpdateAsync(u => u
                .SetProperty(s => s.AgentKind, kind)
                .SetProperty(s => s.GrokRulesState, GrokRulesState.Ready));
        }
        if (earlierTurn)
            await h.InsertTurnAsync("an earlier prompt", "an earlier answer");
        return h;
    }

    // Codex as in v0160-queue-draft.txt, and Grok as in grok-empty-composer.txt.
    private static string Box(AgentKind kind, string text) => kind == AgentKind.Codex
        ? $"\n\u203a {text.ReplaceLineEndings("\n  ")}\n\n  GPT-6.1-Sol medium \u00b7 /test/cwd"
        : $"  \u256d\u2500\u2500\u2500\u2500\u256e\n  \u2502 > {text.ReplaceLineEndings(" \u2502\n  \u2502   ")} \u2502\n"
            + "  \u2570\u2500\u2500\u2500\u2500\u256f\n\n  Shift+Tab:mode  \u2502  Ctrl+x:shortcuts";

    private static async Task SweepAtAsync(BridgeQueueHarness h, DateTime at)
    {
        if (at > h.Now)
            ((ScaledTimeProvider)h.Clock).Advance(at - h.Now);
        await h.Queue.FlushStrandedQueuesAsync(Ct);
    }

    private static async Task<List<string>> IncidentsAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.AgentIncidents.AsNoTracking().Where(i => i.AgentId == h.AgentId
            && i.Kind == AgentIncidentKind.DeliveryVerificationFailed).Select(i => i.Message).ToListAsync();
    }

    private static async Task<int> PagesAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.Alerts.AsNoTracking().CountAsync(a => a.SessionId == h.SessionId);
    }

    private static async Task<SessionQueuedMessage> RowAsync(BridgeQueueHarness h)
    {
        await using var db = BridgeQueueHarness.CreateContext();
        return await db.SessionQueuedMessages.AsNoTracking().SingleAsync(m => m.AgentSessionId == h.SessionId);
    }
}
