using System.Net;
using System.Net.Http.Json;
using Antiphon.Agents.Pty;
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
/// CARD-2813. The mark "unfinished human text" keeps automatic steps away from a terminal. It follows what is known
/// about each write: one that was sent counts, one that never left does not, and an unknown one leaves the mark set.
/// </summary>
[Category("Integration")]
[NotInParallel("MessageQueue")]
public class C2813TerminalInputMarkTests
{
    private const string Draft = "draft";

    [Test]
    [MatrixDataSource]
    public async Task C2813_A_clear_that_failed_keeps_the_mark(
        [Matrix("\r", "\u0003", "\u0015", "\b\b\b\b\b")] string clear,
        [Matrix("refused", "closed", "timeout", "withheld")] string cause)
    {
        await using var h = await CreateAsync();
        await TypeAsync(h, Draft);

        await FailAsync(h, clear, cause);
        Pending(h).ShouldBeTrue("the text is still in the composer");

        await TypeAsync(h, clear);
        Pending(h).ShouldBeFalse();
    }

    [Test]
    [Arguments("refused", false)]
    [Arguments("closed", false)]
    [Arguments("withheld", false)]
    [Arguments("timeout", true)]
    public async Task C2813_Typed_text_that_never_left_leaves_no_mark(string cause, bool marked)
    {
        await using var h = await CreateAsync();

        await FailAsync(h, Draft, cause);
        Pending(h).ShouldBe(marked);

        // The state is that before the call, not an empty one.
        await TypeAsync(h, "\u0003");
        await TypeAsync(h, "ab");
        await FailAsync(h, "c", cause);
        await TypeAsync(h, "\b\b");
        Pending(h).ShouldBe(marked);
    }

    /// <summary>Text that only the queue or another automatic step typed is nobody's draft, and may not hold a seat.</summary>
    [Test]
    [MatrixDataSource]
    public async Task C2813_Automatic_text_leaves_no_mark_when_a_write_is_lost(
        [Matrix("refused", "timeout", "withheld")] string cause, [Matrix("body", "Enter")] string lost)
    {
        await using var h = await CreateAsync();
        if (lost == "Enter")
        {
            await SendAsync(h, "a queued prompt");
            Pending(h).ShouldBeTrue("its Enter comes next");
        }

        await FailAsync(h, lost == "Enter" ? "\r" : "a queued prompt", cause, SendAsync);

        Pending(h).ShouldBeFalse();
    }

    [Test]
    [Arguments("draft before the prompt", true)]
    [Arguments("draft before a refused prompt", true)]
    [Arguments("draft behind the prompt", true)]
    [Arguments("draft after the lost Enter", true)]
    [Arguments("deleted draft behind the prompt", false)]
    [Arguments("deleted draft before the prompt", false)]
    [Arguments("arrow key before the prompt", false)]
    public async Task C2813_A_lost_automatic_Enter_keeps_the_mark_of_a_persons_text(string mix, bool marked)
    {
        await using var h = await CreateAsync();
        if (mix.Contains("before"))
            await TypeAsync(h, mix.StartsWith("arrow") ? "\u001b[A" : Draft);
        if (mix == "deleted draft before the prompt")
            await TypeAsync(h, new string('\b', Draft.Length));
        if (mix == "draft before a refused prompt")
            await FailAsync(h, "a queued prompt", "refused", SendAsync);
        else
            await SendAsync(h, "a queued prompt");
        if (mix.Contains("behind"))
            await TypeAsync(h, Draft);
        if (mix == "deleted draft behind the prompt")
            await TypeAsync(h, new string('\b', Draft.Length));

        await FailAsync(h, "\r", "timeout", SendAsync);
        if (mix == "draft after the lost Enter")
            await TypeAsync(h, Draft);

        Pending(h).ShouldBe(marked);
    }

    /// <summary>An Esc is open until the next character. The lost Enter ends it as an Enter that arrived does.</summary>
    [Test]
    public async Task C2813_An_open_Esc_does_not_outlive_the_lost_automatic_Enter()
    {
        await using var h = await CreateAsync();
        await SendAsync(h, "a queued prompt");
        await TypeAsync(h, "\u001b");
        await FailAsync(h, "\r", "timeout", SendAsync);
        await TypeAsync(h, "x");
        Pending(h).ShouldBeTrue();
        await TypeAsync(h, "\b");
        Pending(h).ShouldBeFalse();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task C2813_A_letter_without_an_answer_counts_before_the_lost_automatic_Enter(bool arrived)
    {
        await using var h = await CreateAsync();
        await SendAsync(h, "a queued prompt");
        var letter = Hold(h, "x");
        var typing = TypeAsync(h, "x");
        await FailAsync(h, "\r", "timeout", SendAsync);

        if (arrived)
        {
            letter.SetResult();
            await typing;
        }
        else
        {
            letter.SetException(Failure("refused"));
            await Should.ThrowAsync<Exception>(() => typing);
        }

        Pending(h).ShouldBe(arrived);
    }

    [Test]
    [Arguments(ConditionalInputOutcomes.ModalBlocked)]
    [Arguments(ConditionalInputOutcomes.Unknown)]
    public async Task C2813_The_guarded_write_of_Claude_follows_the_same_rule(string outcome)
    {
        await using var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        h.Bridge.Adapter.ConditionalOutcomeOverride = outcome;

        await Should.ThrowAsync<Exception>(() => SendAsync(h, "a queued prompt"));
        Pending(h).ShouldBeFalse();

        await TypeAsync(h, Draft);
        await Should.ThrowAsync<Exception>(() => SendAsync(h, "\r"));
        Pending(h).ShouldBeTrue();
        h.Bridge.Adapter.ConditionalInputs.ShouldBe(["a queued prompt", "\r"]);
    }

    [Test]
    public async Task C2813_Answers_out_of_order_keep_the_order_of_the_keys()
    {
        await using var h = await CreateAsync();
        var (letter, enter) = (Hold(h, "a"), Hold(h, "\r"));
        var typing = TypeAsync(h, "a");
        var submitting = TypeAsync(h, "\r");
        enter.SetResult();
        await submitting;
        Pending(h).ShouldBeTrue("the letter has no answer yet");
        letter.SetResult();
        await typing;
        Pending(h).ShouldBeFalse("the Enter came after the letter");
    }

    [Test]
    public async Task C2813_A_late_failure_does_not_restore_an_old_state()
    {
        await using var h = await CreateAsync();
        await TypeAsync(h, Draft);
        var enter = Hold(h, "\r");
        var submitting = TypeAsync(h, "\r");
        await TypeAsync(h, "x");
        enter.SetException(Failure("refused"));
        await Should.ThrowAsync<Exception>(() => submitting);
        await TypeAsync(h, "\b\b\b\b\b");
        Pending(h).ShouldBeTrue("the newer letter was typed behind the draft");
        await TypeAsync(h, "\b");
        Pending(h).ShouldBeFalse();

        var letter = Hold(h, "y");
        var typing = TypeAsync(h, "y");
        await TypeAsync(h, "\u0003");
        letter.SetException(Failure("timeout"));
        await Should.ThrowAsync<Exception>(() => typing);
        Pending(h).ShouldBeFalse("the newer Ctrl-C cleared the composer");
    }

    /// <summary>The mark of a lost Enter ends when the transcript shows that its text was submitted.</summary>
    [Test]
    [Arguments("after", false)]
    [Arguments("before-the-answer", false)]
    [Arguments("other-text", true)]
    [Arguments("older-record", true)] // The same text a moment before, whose record came late.
    [Arguments("newer-text", true)]
    public async Task C2813_The_record_of_the_prompt_ends_the_mark_of_a_lost_Enter(string record, bool marked)
    {
        await using var h = await CreateAsync();
        var before = h.Bridge.Now;
        await TypeAsync(h, PtyInputEncoding.PasteStart + "two\nlines" + PtyInputEncoding.PasteEnd);
        if (record == "before-the-answer")
        {
            var enter = Hold(h, "\r");
            var submitting = TypeAsync(h, "\r");
            await RecordPromptAsync(h, "two\nlines", h.Bridge.Now);
            enter.SetException(Failure("timeout"));
            await Should.ThrowAsync<Exception>(() => submitting);
        }
        else
        {
            await FailAsync(h, "\r", "timeout");
            if (record == "newer-text")
                await TypeAsync(h, "x");
            Pending(h).ShouldBeTrue();
            await RecordPromptAsync(h, record == "other-text" ? "three\nlines" : "two\nlines",
                record == "older-record" ? before.AddSeconds(-10) : h.Bridge.Now);
        }

        Pending(h).ShouldBe(marked);
        if (record == "newer-text")
        {
            await TypeAsync(h, "\b");
            Pending(h).ShouldBeFalse("only the newer letter was left");
        }
    }

    [Test]
    public async Task C2813_The_input_route_keeps_the_mark_of_a_draft_whose_Enter_was_refused()
    {
        await using var h = await CreateAsync();
        using var http = h.Http;
        async Task<HttpStatusCode> PostAsync(string input) =>
            (await http.PostAsJsonAsync($"/api/sessions/{h.SessionId}/input", new { input })).StatusCode;

        (await PostAsync(Draft)).ShouldBe(HttpStatusCode.NoContent);
        h.Bridge.Adapter.BeforeInput = (_, _) => Task.FromException(Failure("closed"));
        (await PostAsync("\r")).ShouldBe(HttpStatusCode.ServiceUnavailable);

        Pending(h).ShouldBeTrue();
    }

    private static bool Pending(PhoneHomeOutageHarness h) => h.Runtime.HasPendingTerminalInput(h.SessionId);

    private static Task TypeAsync(PhoneHomeOutageHarness h, string input) =>
        h.Runtime.SendInteractiveInputAsync(h.SessionId, input, CancellationToken.None, trackManualTurn: false);

    /// <summary>What the queue does: the same terminal, but nobody's draft.</summary>
    private static Task SendAsync(PhoneHomeOutageHarness h, string input) =>
        h.Runtime.SendInputAsync(h.SessionId, input, CancellationToken.None, trackManualTurn: false);

    private static async Task FailAsync(PhoneHomeOutageHarness h, string input, string cause,
        Func<PhoneHomeOutageHarness, string, Task>? write = null)
    {
        var before = h.Bridge.Adapter.BeforeInput;
        h.Bridge.Adapter.BeforeInput = (_, _) => Task.FromException(Failure(cause));
        await Should.ThrowAsync<Exception>(() => (write ?? TypeAsync)(h, input));
        h.Bridge.Adapter.BeforeInput = before;
    }

    /// <summary>The next write of <paramref name="key"/> waits for the test, and the others pass.</summary>
    private static TaskCompletionSource Hold(PhoneHomeOutageHarness h, string key)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var others = h.Bridge.Adapter.BeforeInput;
        h.Bridge.Adapter.BeforeInput = (input, ct) => input == key ? gate.Task : others?.Invoke(input, ct) ?? Task.CompletedTask;
        return gate;
    }

    private static Task RecordPromptAsync(PhoneHomeOutageHarness h, string text, DateTime at) =>
        h.Runtime.PersistTranscriptAsync(h.SessionId, [new SessionRunnerTranscriptEvent(h.SessionId, 1, TranscriptKinds.UserPrompt,
            Guid.NewGuid().ToString("D"), null, new DateTimeOffset(at, TimeSpan.Zero), "user", text, null, null, null, null, null)]);

    private static Exception Failure(string cause) => cause switch
    {
        "refused" => new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused"),
        "closed" => new PhoneHomeTransportException(PhoneHomeProblemTypes.ConnectionClosedBeforeSend, "closed before Input was sent"),
        "withheld" => new ProviderDialogInputRefusedException(ConditionalInputOutcomes.ModalBlocked),
        "timeout" => new TimeoutException("no answer to Input"),
        _ => throw new ArgumentOutOfRangeException(nameof(cause)),
    };

    private static async Task<PhoneHomeOutageHarness> CreateAsync()
    {
        var h = await PhoneHomeOutageHarness.CreateAsync(remote: false);
        h.Bridge.Adapter.CodexComposerChrome = true;
        h.Bridge.Adapter.DialogGuardEnabled = h.Bridge.Adapter.ClaudeComposerChrome = false;
        await using var db = h.Db();
        await db.AgentSessions.Where(s => s.Id == h.SessionId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.AgentKind, AgentKind.Codex));
        return h;
    }
}
