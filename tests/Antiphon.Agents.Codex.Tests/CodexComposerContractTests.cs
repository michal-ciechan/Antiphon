using Antiphon.Agents.Pty;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Codex.Tests;

/// <summary>
/// Herdr/Codex extraction slice 18: what the Codex composer does with what Antiphon types into it, as one body run
/// against BOTH the real codex and FakeCodex (<see cref="CodexContractTarget"/>). These are the measured facts of the
/// former CodexComposerCanaryTests (CARD-0099 S2, codex-cli 0.147.0; deleted: phases A to F are each a row here),
/// plus the production-launch submit (CARD-0133) and the boot-pointer composer evidence (CARD-2046).
/// <para>
/// Ground truth is always the UserPrompt row the production tailer and CodexTranscriptNormalizer produced from the
/// rollout, never the screen, exactly as in the canary. Each composer session first takes one warm-up turn through the
/// production adapter, because the rollout does not exist (and the tailer cannot bind) until something submits; the
/// canary ran phase B first for the same reason, so here phase B runs on a warm session. Unless a row says otherwise
/// the session is launched in the canary's measured shape, paste burst on; the production launch adds
/// <c>disable_paste_burst=true</c>.
/// </para>
/// <para>
/// Asserted: an empty-composer Enter adds no row (A); a body typed together with its CR reaches the rollout, directly or
/// after Enter-only retries (B); a typed LF body lands byte-identical (C); a raw CRLF body lands as one row with each
/// CRLF doubled (D); a bracketed paste row carries the whole body, not a chip (E); a large typed body lands after a
/// settle and Enter-only retries (F); the production launch submits on its first separate Enter (CARD-0133); a typed
/// pointer is whole in the composer before Enter and then submits whole (CARD-2046).
/// </para>
/// <para>
/// Recorded only (logged, never asserted, as in the canary): whether the CR typed in the same write as its body
/// submitted (B: a coin flip on the real CLI, decided by how ConPTY chunks the write; FakeCodex models the
/// inside-the-window case, so the CR is a newline), how many Enters each body took (B to F), and the recorded length and
/// whether the tail survived for the large typed body (F). Run the real rows as <see cref="CodexContractTests"/> says.
/// </para>
/// </summary>
[NotInParallel("CodexContract")]
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public class CodexComposerContractTests
{
    /// <summary>
    /// Canary phase A. Production reader: CodexSubmitConfirmation (RunnerCodexAdapter) and CARD-0055's queue retry press
    /// Enter again and never re-type, which is safe only because Enter on an empty composer submits nothing.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(240_000)]
    public async Task Enter_on_an_empty_composer_submits_nothing(string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = await StartWarmAsync(target, cancellationToken);

        var before = (await codex.UserPromptsAsync(cancellationToken)).Count;
        await codex.WriteAsync("\r", cancellationToken);
        await Task.Delay(1500, cancellationToken);
        await codex.WriteAsync("\r", cancellationToken);
        await Task.Delay(4000, cancellationToken);

        (await codex.UserPromptsAsync(cancellationToken)).Count.ShouldBe(before,
            $"[{target}] two bare Enters on an empty composer must add no prompt row");
    }

    /// <summary>
    /// Canary phase B. Production reader: PtyAgentRunner.SendLineAsync sends its CR as a separate delayed write, and
    /// CARD-0055's queue retry presses Enter again without re-typing. Body and CR typed in ONE write: whether that CR
    /// submitted is RECORDED, never asserted (a coin flip on the real CLI, 1 run of 3 in the 0.147.0 measurement, decided
    /// by how ConPTY chunks the write; FakeCodex folds it to a newline). Asserted, as the canary did: the body reaches
    /// the rollout, directly or after Enter-only retries.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(240_000)]
    public async Task Body_and_CR_in_one_write_lands_after_Enter_only_retries(
        string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = await StartWarmAsync(target, cancellationToken);

        await codex.WriteAsync("CX-ONESHOT reply with exactly OK and nothing else\r", cancellationToken);
        var direct = await codex.WaitForPromptAsync("CX-ONESHOT", TimeSpan.FromSeconds(25), cancellationToken);
        Console.WriteLine($"[{target}] PHASE B text+CR-in-one-write submitted directly: {direct is not null} "
            + "(MEASURED 0.147.0: true on 1 run of 3, false on the other 2; recorded, not asserted)");
        if (direct is not null)
            return;

        var (row, enters) = await SubmitWithRetriesAsync(codex, "CX-ONESHOT", cancellationToken);
        row.ShouldNotBeNull($"[{target}] the one-shot body never reached the rollout, with or without separate Enters");
        Console.WriteLine($"[{target}] PHASE B landed after {enters} separate Enter(s): {Visible(row.Text)}");
    }

    /// <summary>
    /// Canary phase C. Production reader: PtyInputEncoding.NormalizeBody (bodies are LF-normalized before they are typed)
    /// and the transcript confirmation's text match: a typed LF is a literal newline, nothing joined, nothing lost.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(240_000)]
    public async Task Typed_LF_body_lands_byte_identical(string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = await StartWarmAsync(target, cancellationToken);

        var body = PtyInputEncoding.NormalizeBody("CX-LF-HEAD reply with exactly OK\nline two of three\nCX-LF-TAIL");
        await codex.WriteAsync(body, cancellationToken);
        await Task.Delay(700, cancellationToken);
        var (row, enters) = await SubmitWithRetriesAsync(codex, "CX-LF-HEAD", cancellationToken);

        row.ShouldNotBeNull($"[{target}] a typed LF multi-line body never reached the rollout");
        Console.WriteLine($"[{target}] LF body landed after {enters} Enter(s): {Visible(row.Text)}");
        row.Text.ShouldBe(body, $"[{target}] the recorded text must be what was typed, newlines included");
    }

    /// <summary>
    /// Canary phase D. Production reader: PtyInputEncoding.NormalizeBody is load-bearing for Codex because a raw CRLF
    /// body does not fragment into several prompts (Claude's hazard) but lands as ONE prompt with every CRLF doubled to
    /// LF LF, a corruption no length or head/tail check catches.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(240_000)]
    public async Task Raw_CRLF_body_lands_as_one_prompt_with_doubled_newlines(
        string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = await StartWarmAsync(target, cancellationToken);

        var before = (await codex.UserPromptsAsync(cancellationToken)).Count;
        await codex.WriteAsync("CX-CRLF-HEAD reply with exactly OK\r\nsecond line\r\nCX-CRLF-TAIL", cancellationToken);
        await Task.Delay(1200, cancellationToken);
        var (row, enters) = await SubmitWithRetriesAsync(codex, "CX-CRLF-HEAD", cancellationToken);
        await Task.Delay(2000, cancellationToken);
        var added = (await codex.UserPromptsAsync(cancellationToken)).Count - before;

        row.ShouldNotBeNull($"[{target}] a raw CRLF body never reached the rollout");
        Console.WriteLine($"[{target}] CRLF body landed after {enters} Enter(s) as {added} row(s): {Visible(row.Text)}");
        added.ShouldBe(1, $"[{target}] a raw CRLF body must not fragment (a mid-body CR is not Enter)");
        row.Text!.ShouldContain("\n\n", Case.Sensitive, $"[{target}] each CRLF doubles to LF LF");
        row.Text!.ShouldContain("CX-CRLF-TAIL");
    }

    /// <summary>
    /// Canary phase E. Production reader: CARD-0055's confirm-by-text-match (CodexSubmitConfirmation, the queue's
    /// transcript verdict) needs the rollout row to carry the pasted BODY, never the on-screen placeholder chip.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(240_000)]
    public async Task Bracketed_paste_lands_whole_as_the_body_not_a_placeholder(
        string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = await StartWarmAsync(target, cancellationToken);

        var body = BuildMarkedBody("CX-PASTE", 40);
        await codex.WriteAsync(PtyInputEncoding.EncodeBody(body), cancellationToken);
        await codex.WaitForQuietAsync(TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(60), cancellationToken);
        var (row, enters) = await SubmitWithRetriesAsync(codex, "CX-PASTE-HEAD", cancellationToken);

        row.ShouldNotBeNull($"[{target}] a bracketed paste of {body.Length} chars never reached the rollout");
        Console.WriteLine($"[{target}] paste of {body.Length} chars landed as {row.Text!.Length} after {enters} Enter(s)");
        row.Text.ShouldNotContain("[Pasted Content", Case.Sensitive, $"[{target}] the row carries the body, not the chip");
        row.Text.ShouldContain("CX-PASTE-TAIL", Case.Sensitive, $"[{target}] the paste lands whole");
    }

    /// <summary>
    /// Canary phase F. Production reader: the conservative Codex inline ceiling (PtyDeliveryCeilings.RequiresJoinSafeDelivery)
    /// and CARD-0055's Enter-only retry: a large typed body is not clipped (no CARD-0027 one-chunk clip) but needs the
    /// composer to settle and possibly more than one Enter; it lands with Enter-only retries. The Enter count and any
    /// clip are recorded, as in the canary.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(240_000)]
    public async Task Large_typed_body_lands_after_settle_and_Enter_only_retries(
        string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = await StartWarmAsync(target, cancellationToken);

        var body = PtyInputEncoding.NormalizeBody(BuildMarkedBody("CX-TYPED", 60));
        await codex.WriteAsync(body, cancellationToken);
        await codex.WaitForQuietAsync(TimeSpan.FromMilliseconds(1500), TimeSpan.FromSeconds(60), cancellationToken);
        var (row, enters) = await SubmitWithRetriesAsync(codex, "CX-TYPED-HEAD", cancellationToken);

        row.ShouldNotBeNull($"[{target}] a {body.Length}-char typed body never reached the rollout after Enter-only retries");
        Console.WriteLine($"[{target}] typed {body.Length} chars, recorded {row.Text!.Length} after {enters} Enter(s); "
            + $"tail={row.Text.Contains("CX-TYPED-TAIL", StringComparison.Ordinal)} (MEASURED 0.147.0: whole, two Enters)");
    }

    /// <summary>
    /// CARD-0133. Production reader: CodexLaunchArgs.DisablePasteBurst on every launch, and PtyAgentRunner.SendLineAsync's
    /// shape (body, a 20 ms gap, a separate CR). With the paste burst disabled that first CR submits; with it on, the CR
    /// lands inside the burst window and folds (the boot wedge).
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(180_000)]
    public async Task Production_launch_submits_on_the_first_separate_Enter(
        string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = CodexContractTargets.Create(target);
        await codex.StartSessionAsync(pasteBurst: false, cancellationToken);
        (await codex.Adapter.WaitForReadyAsync(cancellationToken)).ShouldBeTrue($"[{target}] ready");

        await codex.WriteAsync("CX-PROD-ONE reply with exactly OK", cancellationToken);
        await Task.Delay(20, cancellationToken);
        await codex.WriteAsync("\r", cancellationToken);
        var row = await codex.WaitForPromptAsync("CX-PROD-ONE", TimeSpan.FromSeconds(20), cancellationToken);

        row.ShouldNotBeNull($"[{target}] with disable_paste_burst=true the first separate Enter must submit");
        row.Text.ShouldBe("CX-PROD-ONE reply with exactly OK");
    }

    /// <summary>
    /// CARD-2046 (the composer half of CodexBootPointerCanaryTests, which stays in Antiphon.Tests on the database queue
    /// path). Production reader: CodexPointerComposerEvidence.IsComplete, the queue's "whole-composer" milestone before
    /// it presses Enter: the typed brief pointer must be readable whole in the composer region above the model footer,
    /// and then submit as the UserPrompt.
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(180_000)]
    public async Task Typed_pointer_is_whole_in_the_composer_before_Enter(string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = CodexContractTargets.Create(target);
        await codex.StartSessionAsync(pasteBurst: false, cancellationToken);
        (await codex.Adapter.WaitForReadyAsync(cancellationToken)).ShouldBeTrue($"[{target}] ready");

        var task = new AgentTask
        {
            Id = Guid.NewGuid(), Role = AgentTaskRole.Code, Workspace = WorkspaceMode.Worktree, Title = "Codex contract pointer",
        };
        var briefPath = $".antiphon/inbox/{task.Id:D}.md";
        var pointer = DelegationReportFormatter.BuildBriefPointer(
            task, new DelegationSettings(), briefPath, 4096, AgentKind.Codex);
        await codex.WriteAsync(PtyInputEncoding.WrapIfMultiline(PtyInputEncoding.NormalizeBody(pointer)), cancellationToken);

        var whole = false;
        var screen = "";
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline && !whole)
        {
            screen = (await codex.Client.GetSnapshotAsync(codex.SessionId, cancellationToken)).RenderedScreen;
            whole = CodexPointerComposerEvidence.IsComplete(screen, pointer);
            if (!whole)
                await Task.Delay(100, cancellationToken);
        }
        whole.ShouldBeTrue($"[{target}] the typed pointer must be whole in the composer before Enter. Screen:\n{screen}");

        await codex.WriteAsync("\r", cancellationToken);
        var row = await codex.WaitForPromptAsync(DelegationReportFormatter.TaskMarker(task.Id), TimeSpan.FromSeconds(20), cancellationToken);
        row.ShouldNotBeNull($"[{target}] the pointer must submit on Enter");
        PromptSubmissionMatch.IsCompleteIn(pointer, row.Text).ShouldBeTrue($"[{target}] the whole pointer: {row.Text}");
    }

    /// <summary>
    /// CARD-2437: codex-cli 0.177 draws the composer between two full-width U+2500 rules, directly over the model
    /// footer (measured fixtures v0177-idle and v0177-astra-typed in Antiphon.Agents.Pty.Tests). Production readers:
    /// CodexStartupScreen's ruled-composer step and CodexPointerComposerEvidence. Asserted on the idle composer at the
    /// ready gate and on a wrapped typed body: the row over the composer's first row and the row under its last row are
    /// each a rule as wide as the 120-column grid, and the bottom rule sits directly over the footer.
    /// <para>
    /// CARD-2500, the real CLI on Windows: codex-cli 0.177.4 under modern ConPTY keeps the same geometry but leaves both
    /// rule rows blank, because it draws the rules only when it detects colour support and on Windows it does not
    /// detect any from TERM=xterm-256color (measured 2026-12-15: the raw stream carries no colour SGR at all, only bold
    /// and dim; the idle grid reads tips, blank, blank, composer, blank, footer, shortcuts row). The rules came back
    /// with FORCE_COLOR=3 in the child environment, not with COLORTERM=truecolor alone, and the warning-free launch
    /// (child TMP outside the CODEX_HOME's temp root) drew no rules either. Antiphon sets neither variable on a Codex
    /// launch, so a production Windows composer can have blank rows where Linux draws rules, which the production
    /// reader already takes (CodexStartupScreen skips one blank row over the footer). Whether 0.177.4 draws them on
    /// Windows also follows something the test host inherits from the shell that launched it: the same build drew blank
    /// rows when the tests started from PowerShell and both full-width rules when they started from Git Bash, with every
    /// differing environment name unset (Review 925f943b, 2026-12-15). So on the real CLI on Windows the row accepts
    /// either layout as long as it is consistent: both rule rows are full-width rules, or both are blank. Linux and
    /// FakeCodex (which draws the Linux layout on every platform) must draw both rules.
    /// </para>
    /// <para>
    /// The footer is the <c>GPT-&lt;model&gt; &lt;effort&gt; · &lt;cwd&gt;</c> row, read as the production readers read it
    /// (<c>TryReadFooterOnlyModel</c>), not the 0.170+ row under it: the agents/shortcuts row on an idle composer, or the
    /// lone <c>⚠ 1 warning · f2 to view</c> chip once text is typed. Both have a <c>·</c>-separated left half of two
    /// or more words, so a bare <c>IsModelEffortCwdFooter</c> scan took them for the footer on every real 0.177 grid
    /// (the measured Linux fixtures included).
    /// </para>
    /// </summary>
    [Test]
    [Arguments("fake")]
    [Arguments("real")]
    [Timeout(180_000)]
    public async Task Composer_is_drawn_between_full_width_rules(string target, CancellationToken cancellationToken)
    {
        CodexContractTargets.SkipIfNotEligible(target);
        await using var codex = CodexContractTargets.Create(target);
        await codex.StartSessionAsync(pasteBurst: false, cancellationToken);
        (await codex.Adapter.WaitForReadyAsync(cancellationToken)).ShouldBeTrue($"[{target}] ready");

        var idle = (await codex.Client.GetSnapshotAsync(codex.SessionId, cancellationToken)).RenderedScreen;
        var blankRowsAllowed = codex.IsReal && OperatingSystem.IsWindows();
        AssertComposerChrome(target, "idle", idle, expectedComposerRows: 1, blankRowsAllowed);

        var body = "CX-RULED " + string.Concat(Enumerable.Repeat("wrapped composer text ", 8)).TrimEnd();
        await codex.WriteAsync(body, cancellationToken);
        var typed = "";
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            typed = (await codex.Client.GetSnapshotAsync(codex.SessionId, cancellationToken)).RenderedScreen;
            if (CodexPointerComposerEvidence.IsComplete(typed, body))
                break;
            await Task.Delay(100, cancellationToken);
        }
        CodexPointerComposerEvidence.IsComplete(typed, body)
            .ShouldBeTrue($"[{target}] the typed body must be whole in the ruled composer. Screen:\n{typed}");
        AssertComposerChrome(target, "typed", typed, expectedComposerRows: 2, blankRowsAllowed);
    }

    private static void AssertComposerChrome(
        string target, string phase, string screen, int expectedComposerRows, bool blankRowsAllowed)
    {
        const int gridColumns = 120;
        var lines = CodexStartupScreen.NormalizeLines(screen);
        var footer = Array.FindLastIndex(lines, line => CodexStartupScreen.IsModelEffortCwdFooter(line)
            && CodexStartupScreen.TryReadFooterOnlyModel(line.Trim(), out _));
        footer.ShouldBeGreaterThan(2, $"[{target}] {phase}: a model footer. Screen:\n{screen}");

        var bottomRule = footer - 1;
        var rulesDrawn = !blankRowsAllowed || lines[bottomRule].Length > 0;
        IsRuleRow(lines[bottomRule], gridColumns, rulesDrawn)
            .ShouldBeTrue($"[{target}] {phase}: the row directly over the footer must be {RuleRowName(blankRowsAllowed)}. Screen:\n{screen}");

        var top = bottomRule - 1;
        while (top >= 0 && !CodexStartupScreen.TryParseComposer(lines[top], out _, out _))
            top--;
        top.ShouldBeGreaterThan(0, $"[{target}] {phase}: a composer row over the bottom rule row. Screen:\n{screen}");
        (bottomRule - top).ShouldBe(expectedComposerRows, $"[{target}] {phase}: composer rows. Screen:\n{screen}");
        IsRuleRow(lines[top - 1], gridColumns, rulesDrawn)
            .ShouldBeTrue($"[{target}] {phase}: the row over the composer must be "
                + $"{(rulesDrawn ? "a full-width rule, like the row over the footer" : "blank, like the row over the footer")}. Screen:\n{screen}");
    }

    private static bool IsRuleRow(string line, int columns, bool rulesDrawn) =>
        rulesDrawn ? IsFullWidthRule(line, columns) : line.Length == 0;

    private static string RuleRowName(bool blankRowsAllowed) =>
        blankRowsAllowed ? "a full-width rule or the blank row Windows Codex can draw in its place" : "a full-width rule";

    private static bool IsFullWidthRule(string line, int columns) =>
        CodexStartupScreen.IsComposerRuleRow(line) && line.Trim().Length == columns;

    /// <summary>
    /// Launch (canary shape, paste burst on), reach the composer through the production ready gate, and take one
    /// warm-up turn through the production adapter so the rollout exists and the tailer is bound.
    /// </summary>
    private static async Task<CodexContractTarget> StartWarmAsync(string target, CancellationToken cancellationToken)
    {
        var codex = CodexContractTargets.Create(target);
        try
        {
            await codex.StartSessionAsync(pasteBurst: true, cancellationToken);
            (await codex.Adapter.WaitForReadyAsync(cancellationToken)).ShouldBeTrue($"[{target}] ready");
            await codex.Adapter.SendPromptAsync("CX-WARM reply with exactly OK", cancellationToken);
            (await codex.Adapter.WaitForTurnCompleteAsync(cancellationToken)).TurnCompleted
                .ShouldBeTrue($"[{target}] the warm-up turn must complete from the rollout");
            (await codex.WaitForPromptAsync("CX-WARM", TimeSpan.FromSeconds(10), cancellationToken))
                .ShouldNotBeNull($"[{target}] the warm-up prompt row");
            return codex;
        }
        catch
        {
            await codex.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// Presses Enter and waits, then re-presses: Enter only, never a re-type (CARD-0055's retry contract). Returns how
    /// many Enters it took.
    /// </summary>
    private static async Task<(SessionRunnerTranscriptEvent? Row, int Enters)> SubmitWithRetriesAsync(
        CodexContractTarget codex, string marker, CancellationToken cancellationToken, int maxEnters = 3)
    {
        for (var i = 1; i <= maxEnters; i++)
        {
            await codex.WriteAsync("\r", cancellationToken);
            var row = await codex.WaitForPromptAsync(marker, TimeSpan.FromSeconds(i == 1 ? 30 : 15), cancellationToken);
            if (row is not null)
                return (row, i);
        }
        return (null, maxEnters);
    }

    private static string BuildMarkedBody(string marker, int lines)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(marker).Append("-HEAD reply with exactly OK and nothing else\n");
        for (var i = 0; i < lines; i++)
            sb.Append(marker).Append('-').Append(i.ToString("D3"))
              .Append(" filler line to give the body real size, paths like C:/src/Antiphon/x.cs\n");
        sb.Append(marker).Append("-TAIL");
        return sb.ToString();
    }

    private static string Visible(string? s) =>
        s is null ? "<null>" : s.Replace("\r", "<CR>").Replace("\n", "<LF>");
}
