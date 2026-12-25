using System.Text.RegularExpressions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Pty.Tests;

[Category("Unit")]
public class ClaudeStartupReadinessTests
{
    [Test]
    public async Task Redraw_is_not_clearance_before_the_probe()
    {
        var fake = new EffortTestScreen();
        var phase = -1;
        fake.AfterWrite = (_, key) => { if (key == "\r" && phase < 0) phase = 0; };
        fake.OnSnapshot = f =>
        {
            if (phase < 0 || phase > 4) return;
            f.Override = phase++ switch { 0 => "", 1 => ">\n? for shortcuts", 2 => f.Template, _ => null };
        };
        var premature = false;
        var original = fake.AfterWrite;
        fake.AfterWrite = (f, key) => { original(f, key); if (key.StartsWith("zz") && phase < 5) premature = true; };
        var result = await fake.ReadyAsync();
        result.Ready.ShouldBeTrue(fake.Evidence);
        premature.ShouldBeFalse(fake.Evidence);
        fake.ClearObservations.ShouldBeGreaterThanOrEqualTo(2);
        fake.Composer.ShouldBeEmpty();
        fake.Raw.ShouldContain("Keep xhigh");
    }

    [Test, Arguments("static-hold"), Arguments("phased")]
    public async Task Settle_trace_fires_on_gate_changes_not_per_poll(string row)
    {
        // RunAsync passes its log as the resolver's trace, so the "Claude startup:" line carries
        // each change of the clearance gate — and ONLY the changes. A 50 ms heartbeat through the
        // server logger would be noise, so a static hold must produce a handful of lines, not one
        // per poll.
        var fake = new EffortTestScreen { SwallowEnters = row == "static-hold" ? 100 : 0 };
        if (row == "phased")
        {
            var phase = -1;
            fake.AfterWrite = (_, key) => { if (key == "\r" && phase < 0) phase = 0; };
            fake.OnSnapshot = f =>
            {
                if (phase < 0 || phase > 4) return;
                f.Override = phase++ switch { 0 => "", 1 => ">\n? for shortcuts", 2 => f.Template, _ => null };
            };
        }
        using var cts = new CancellationTokenSource();
        var task = row == "static-hold"
            ? fake.ReadyAsync(totalMs: 5500, maxWrites: 100, ct: cts.Token)
            : fake.ReadyAsync(ct: cts.Token);
        try
        {
            (await Task.WhenAny(task, Task.Delay(row == "static-hold" ? 8000 : 20000)))
                .ShouldBe(task, "operation completed before independent watchdog");
            var result = await task;
            // Resolver-originated lines: not the fake's own read/write journal, not the one
            // end-of-resolution detail line RunAsync logs.
            var resolver = fake.Trace
                .Where(t => !Regex.IsMatch(t, @"^\d+: (read|write) ") && !t.StartsWith("requested="))
                .ToArray();
            var evidence = fake.Evidence + "\n--- resolver lines ---\n" + string.Join("\n", resolver);
            if (row == "static-hold")
            {
                result.Ready.ShouldBeFalse(evidence);
                fake.Snapshots.ShouldBeGreaterThanOrEqualTo(40, evidence);
                resolver.Length.ShouldBeLessThanOrEqualTo(6, "gate CHANGES, not polls:\n" + evidence);
            }
            else
            {
                result.Ready.ShouldBeTrue(evidence);
                resolver.Length.ShouldBeGreaterThanOrEqualTo(2, evidence);
                resolver.Any(t => t.Contains("parse")).ShouldBeTrue(evidence);
                resolver.Any(t => t.Contains("unsettled")).ShouldBeTrue(evidence);
            }
        }
        finally { await cts.CancelAsync(); try { await task; } catch (OperationCanceledException) { } }
    }

    [Test, Arguments(true), Arguments(false)]
    public async Task C0453_built_in_effort_copy_clears_before_the_composer_probe(bool cancelFirst)
    {
        var fake = EffortTestScreen.BuiltIn(cancelFirst);
        var result = await fake.ReadyAsync();
        result.Outcome.ShouldBe(ClaudeReadinessOutcome.Ready, fake.Evidence);
        fake.AppliedEffort.ShouldBe("xhigh", fake.Evidence);
        fake.AcceptedOption.ShouldBe(1);
        fake.Composer.ShouldBeEmpty();
    }

    [Test]
    public async Task C0453_an_unknown_dialog_fails_closed_naming_its_first_rows_without_secrets()
    {
        const string secret = "sk-ant-oat01-Zq9Xw8Vu7Ts6Rq5Po4Nm3Lk2Ji1Hg0";
        var screen = EffortTestScreen.BuiltInCopy(cancelFirst: true)
            .Replace("Switch your default effort to high?", "Change your defaults?")
            .Replace("task. You can change this any time with /effort.", "task. Token " + secret);
        var fake = new EffortTestScreen { Override = screen };
        var result = await fake.ReadyAsync(totalMs: 1500);
        result.Outcome.ShouldBe(ClaudeReadinessOutcome.ProbeFailed, fake.Evidence);
        fake.Writes.Select(w => w.Key).ShouldNotContain("\r", fake.Evidence);
        fake.Writes.Select(w => w.Key).Intersect(ClaudeTrustDialogKeys.HighlightNextCandidates).ShouldBeEmpty(fake.Evidence);
        foreach (var row in new[] { "Claude Code v2.1.263", "Change your defaults?", "> No, keep xhigh", "Yes, use high effort by default", "<redacted " })
            result.Detail.ShouldContain(row, Case.Sensitive, result.Detail);
        result.Detail.ShouldNotContain("Zq9Xw8Vu7Ts6", Case.Sensitive, result.Detail);
    }

    // CARD-0453 D-2: every unbroken run of 16+ characters (symbols included) is redacted, and a
    // run or cut-off token that ends a full-width row also redacts the run that starts the next row.
    private const string Rule = "────────────────────────────────────────";

    [Test, Arguments("wrapped"), Arguments("short"), Arguments("symbols"), Arguments("digits")]
    public void C0453_screen_head_redacts_secrets_and_keeps_dialog_text(string shape)
    {
        var (screen, pieces) = shape switch
        {
            // Both halves under 16 (15 and 11); the first row is full width (40).
            "wrapped" => (Rule + "\nPaste your API key here: sk-ant-oat01-Zq\nu7Ts6Rq5Po4 then press Enter\n" + Rule,
                new[] { "sk-ant-oat01-Zq", "u7Ts6Rq5Po4" }),
            "short" => (Rule + "\nToken abcdEFGH12345678xyz here\n" + Rule, ["abcdEFGH12345678xyz"]),
            "symbols" => (Rule + "\nPassword: Ab!#@~cd%^&*ef(9)0 ok\n" + Rule, ["Ab!#@~cd%^&*ef(9)0"]),
            _ => (Rule + "\nPIN 1234567890123456 set\n" + Rule, ["1234567890123456"])
        };
        foreach (var piece in pieces) screen.ShouldContain(piece);
        "Paste your API key here: sk-ant-oat01-Zq".Length.ShouldBe(Rule.Length);
        var head = ClaudeStartupReadiness.ScreenHead(screen);
        foreach (var piece in pieces) head.ShouldNotContain(piece, Case.Sensitive, head);
        head.ShouldContain("<redacted ", Case.Sensitive, head);
        foreach (var word in shape switch
                 {
                     "wrapped" => new[] { "Paste your API key here:", "then press Enter" },
                     "short" => ["Token", "here"],
                     "symbols" => ["Password:", "ok"],
                     _ => ["PIN", "set"]
                 })
            head.ShouldContain(word, Case.Sensitive, head);
    }

    // CARD-2735 (CARD-0453 review): in a boxed dialog every row reaches the right border, so a
    // border counted as text made every row "full width" and lost its last and first word.
    [Test]
    public void C2735_screen_head_does_not_treat_a_box_border_as_text()
    {
        const string screen = """
            ╭──────────────────────────────────────────╮
            │ Do you want to continue with setup?      │
            │ Choose an option below to proceed        │
            │ Key: sk-ant-oat01-Zq9Xw8Vu7Ts6           │
            │ > Yes, continue                          │
            ╰──────────────────────────────────────────╯
            """;
        var head = ClaudeStartupReadiness.ScreenHead(screen);
        foreach (var row in new[] { "Do you want to continue with setup?", "Choose an option below to proceed", "Key: <redacted ", "> Yes, continue" })
            head.ShouldContain(row, Case.Sensitive, head);
        head.ShouldNotContain("Zq9Xw8Vu7Ts6", Case.Sensitive, head);
        head.Split("<redacted ").Length.ShouldBe(2, head);
    }

    [Test]
    public void C0453_screen_head_keeps_ordinary_dialog_text_readable()
    {
        var head = ClaudeStartupReadiness.ScreenHead(EffortTestScreen.BuiltInCopy(cancelFirst: true));
        foreach (var row in new[] { "Claude Code v2.1.263", "Fable 5.1 with xhigh effort · Claude Max", "Switch your default effort to high?",
                     "high is the default effort for Fable 5.1 and is recommended for most coding tasks; xhigh spends more tokens per",
                     "> No, keep xhigh", "Yes, use high effort by default" })
            head.ShouldContain(row, Case.Sensitive, head);
    }

    [Test]
    public async Task A_contradictory_resulting_effort_fails_readiness()
    {
        var fake = new EffortTestScreen { ResultBanner = "high" };
        (await fake.ReadyAsync()).Outcome.ShouldBe(ClaudeReadinessOutcome.EffortFailed, fake.Evidence);
        fake.TokenWrites.ShouldBe(0);
    }

    [Test]
    public async Task A_scrolled_away_effort_banner_does_not_block_confirmed_clearance()
    {
        var fake = new EffortTestScreen { ShowBanner = false };
        (await fake.ReadyAsync()).Ready.ShouldBeTrue(fake.Evidence);
        fake.AppliedEffort.ShouldBe("xhigh");
        fake.TokenWrites.ShouldBe(1);
        fake.ClearObservations.ShouldBeGreaterThanOrEqualTo(2);
        fake.Composer.ShouldBeEmpty();
    }

    [Test, Arguments("after-echo"), Arguments("before-echo")]
    public async Task A_late_dialog_requires_a_fresh_post_clearance_round_trip(string row)
    {
        var fake = new EffortTestScreen { Dialog = false };
        var pending = false;
        fake.AfterWrite = (f, key) =>
        {
            if (!key.StartsWith("zz") || f.TokenWrites != 1) return;
            if (row == "before-echo") f.Dialog = true;
            else pending = true;
        };
        var echoed = false;
        fake.OnSnapshot = f =>
        {
            if (!pending) return;
            if (!echoed) { echoed = true; return; }
            f.Template += "\nHistorical zzdeadbeef";
            f.Dialog = true;
            pending = false;
        };
        (await fake.ReadyAsync()).Ready.ShouldBeTrue(fake.Evidence);
        fake.TokenWrites.ShouldBe(2, "a new post-dialog round trip is required\n" + fake.Evidence);
        fake.Writes.Count(w => w.Key == "\x15" && !w.Dialog).ShouldBe(1);
        fake.Composer.ShouldBeEmpty();
    }

    [Test, Arguments("trust-effort"), Arguments("effort-trust"), Arguments("effort-permission"), Arguments("effort-choice")]
    public async Task Startup_dialog_chains_preserve_each_gate(string row)
    {
        const string trust = "Do you trust this folder?\n1. Yes, I trust this folder\n2. No";
        var fake = new EffortTestScreen();
        if (row == "trust-effort") fake.Override = trust;
        fake.AfterWrite = (f, key) =>
        {
            if (key == "1") { f.Override = null; return; }
            if (key != "\r") return;
            f.Override = row switch { "effort-trust" => trust, "effort-permission" => "Do you want to proceed?\n1. Yes", "effort-choice" => "Choose an option?\nEnter to confirm", _ => null };
        };
        var result = await fake.ReadyAsync();
        result.Ready.ShouldBeTrue(fake.Evidence);
        fake.AppliedEffort.ShouldBe("xhigh");
        if (row is "effort-permission" or "effort-choice")
        {
            result.Outcome.ShouldBe(ClaudeReadinessOutcome.NotAnswerable);
            fake.Writes.Select(w => w.Key).ShouldBe(["\r"]);
        }
        else { fake.Writes.Select(w => w.Key).ShouldContain("1"); fake.TokenWrites.ShouldBe(1); fake.Composer.ShouldBeEmpty(); }
    }

    [Test]
    public async Task Recurring_dialogs_cannot_renew_the_readiness_deadline()
    {
        var fake = new EffortTestScreen { Dialog = false };
        fake.AfterWrite = (f, key) => { if (key.StartsWith("zz")) f.Dialog = true; };
        using var cts = new CancellationTokenSource();
        var task = fake.ReadyAsync(totalMs: 5500, maxWrites: 100, ct: cts.Token);
        try
        {
            (await Task.WhenAny(task, Task.Delay(8000))).ShouldBe(task, "operation completed before independent 8-second watchdog");
            (await task).Ready.ShouldBeFalse(fake.Evidence);
            fake.Clock.Elapsed.TotalMilliseconds.ShouldBeLessThan(6500);
        }
        finally { await cts.CancelAsync(); try { await task; } catch (OperationCanceledException) { } }
    }

    [Test]
    public async Task Interrupted_probes_share_the_token_write_limit()
    {
        var fake = new EffortTestScreen { Dialog = false };
        fake.AfterWrite = (f, key) => { if (key.StartsWith("zz")) f.Dialog = true; };
        (await fake.ReadyAsync(totalMs: 20000, maxWrites: 2)).Ready.ShouldBeFalse(fake.Evidence);
        fake.TokenWrites.ShouldBe(2);
    }

    [Test, Arguments("settle"), Arguments("navigation"), Arguments("clearance"), Arguments("exit")]
    public async Task Cancellation_and_exit_stop_startup_input(string row)
    {
        var fake = new EffortTestScreen { Highlight = row == "navigation" ? 2 : 1, SwallowEnters = 100 };
        using var cts = new CancellationTokenSource();
        var entered = new TaskCompletionSource();
        var exited = new TaskCompletionSource();
        fake.AfterWrite = (_, _) => entered.TrySetResult();
        var task = fake.ReadyAsync(exited: exited.Task, ct: cts.Token);
        if (row is "navigation" or "clearance") await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var count = fake.Writes.Count;
        if (row == "exit") { exited.SetResult(); (await task).Outcome.ShouldBe(ClaudeReadinessOutcome.Exited); }
        else { await cts.CancelAsync(); await Should.ThrowAsync<OperationCanceledException>(async () => await task); }
        fake.Writes.Count.ShouldBe(count);
    }

    // CARD-2402 S2 / D-5: the bypass warning is answered only for a flagged launch, and only by
    // moving the highlight to Yes before one Enter. The screen flips inside the write callback,
    // so a successful poll returns on the next snapshot; the short budgets bound the failures.
    [Test]
    public async Task C2402_BypassLaunch_moves_to_yes_and_enters_once()
    {
        var screen = new BypassScreen();
        var result = await screen.ReadyAsync(permissionBypassLaunch: true);
        screen.Enters.ShouldBe(1, screen.Evidence);
        screen.Writes.ShouldBe(["j", "\r"], screen.Evidence);
        result.Outcome.ShouldBe(ClaudeReadinessOutcome.Ready, screen.Evidence);
        result.Ready.ShouldBeTrue(screen.Evidence);
        screen.Accepted.ShouldBe(1, "one success line per accepted dialog\n" + screen.Evidence);
    }

    [Test]
    public async Task C2402_FlagOff_does_not_write()
    {
        var screen = new BypassScreen();
        var result = await screen.ReadyAsync(permissionBypassLaunch: false);
        screen.Writes.Count.ShouldBe(0, screen.Evidence);
        result.Outcome.ShouldBe(ClaudeReadinessOutcome.NotAnswerable, screen.Evidence);
    }

    [Test]
    public async Task C2402_LookAlike_does_not_write()
    {
        var screen = new BypassScreen { Title = BypassPermissionsFixture.ChangedTitle };
        var result = await screen.ReadyAsync(permissionBypassLaunch: true);
        screen.Writes.Count.ShouldBe(0, screen.Evidence);
        result.Outcome.ShouldBe(ClaudeReadinessOutcome.NotAnswerable, screen.Evidence);
    }

    [Test]
    public async Task C2402_NoHighlight_never_sends_enter()
    {
        var screen = new BypassScreen { MovesOn = null };
        var result = await screen.ReadyAsync(permissionBypassLaunch: true);
        screen.Enters.ShouldBe(0, screen.Evidence);
        result.Outcome.ShouldBe(ClaudeReadinessOutcome.BypassFailed, screen.Evidence);
        result.Ready.ShouldBeFalse(screen.Evidence);
        screen.Exited.ShouldBeFalse("Enter on No exits the CLI\n" + screen.Evidence);
    }

    [Test]
    public async Task C2402_StuckYes_sends_at_most_two_enters_then_blocks()
    {
        var screen = new BypassScreen { OnYes = true, ClearsOnEnter = false };
        var result = await screen.ReadyAsync(permissionBypassLaunch: true);
        screen.Enters.ShouldBe(2, screen.Evidence);
        result.Outcome.ShouldBe(ClaudeReadinessOutcome.BypassFailed, screen.Evidence);
        result.Ready.ShouldBeFalse(screen.Evidence);
    }

    /// <summary>The bypass warning as a scripted screen: moves to Yes on one key, clears on Enter-on-Yes.</summary>
    private sealed class BypassScreen
    {
        public string Title { get; init; } = BypassPermissionsFixture.Title;
        public bool OnYes { get; set; }
        public string? MovesOn { get; init; } = "j";
        public bool ClearsOnEnter { get; init; } = true;
        public bool Cleared { get; private set; }
        public bool Exited { get; private set; }
        public int Accepted { get; private set; }
        public List<string> Writes { get; } = [];
        public List<string> Trace { get; } = [];
        public int Enters => Writes.Count(w => w == "\r");
        public string Evidence => string.Join("\n", Trace);

        public Task<string> SnapshotAsync(CancellationToken ct) => Task.FromResult(
            Cleared ? BypassPermissionsFixture.Composer : BypassPermissionsFixture.Screen(OnYes, title: Title));

        public Task WriteAsync(string key, CancellationToken ct)
        {
            Writes.Add(key);
            Trace.Add($"write {ClaudeTrustDialogKeys.Name(key)} (onYes={OnYes})");
            if (Cleared) return Task.CompletedTask;
            if (key == MovesOn && !OnYes) OnYes = true;
            else if (key == "\r" && !OnYes) Exited = true;
            else if (key == "\r" && ClearsOnEnter) Cleared = true;
            return Task.CompletedTask;
        }

        public Task<ClaudeReadinessResult> ReadyAsync(bool permissionBypassLaunch) => ClaudeStartupReadiness.RunAsync(
            "zzdeadbeef", SnapshotAsync, WriteAsync, new ClaudeEffortIntent(),
            new ClaudeReadinessOptions(ComposerProbeOptions.FromMilliseconds(0, 25, 1000, 500, 3),
                TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(400))
            { HighlightSettle = TimeSpan.FromMilliseconds(50) },
            Trace.Add, new TaskCompletionSource().Task, CancellationToken.None,
            permissionBypassLaunch: permissionBypassLaunch,
            onBypassAccepted: detail => { Accepted++; Trace.Add("accepted: " + detail); });
    }
}
