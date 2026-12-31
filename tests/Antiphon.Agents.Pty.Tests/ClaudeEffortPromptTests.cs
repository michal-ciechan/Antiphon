using System.Text.RegularExpressions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Pty.Tests;

[Category("Unit")]
public class ClaudeEffortPromptTests
{
    internal static readonly ClaudeEffortMenu CapturedMenu = new("Use Fable 5.1 at high effort by default?",
        "Keep xhigh", "Switch Fable 5.1 to high effort", "xhigh", "high", ClaudeEffortOption.Keep);

    [Test, Arguments(0), Arguments(1), Arguments(2)]
    public void Captured_screens_are_effort_choices(int capture)
    {
        var screen = EffortTestScreen.Capture(capture);
        var detected = ClaudeBlockingPromptDetector.Detect(screen);
        detected.ShouldNotBeNull();
        detected.Kind.ShouldBe(ClaudeBlockingPromptKind.EffortChoice);
        ClaudeBlockingPromptDetector.IsBlocked(screen).ShouldBeTrue();
        ClaudeEffortPrompt.Parse(screen).ShouldBe(CapturedMenu);
    }

    [Test, Arguments("marker"), Arguments("CRLF"), Arguments("borders"), Arguments("case-space"), Arguments("wrapped-question"), Arguments("wrapped-switch")]
    public void Synthetic_layout_variants_preserve_option_structure(string variant)
    {
        var screen = EffortTestScreen.Capture(0);
        screen = variant switch
        {
            "marker" => screen.Replace("> Keep", "❯ Keep"),
            "CRLF" => screen.Replace("\n", "\r\n"),
            "borders" => string.Join("\n", screen.Split('\n').Select(r => "│ " + r + " │")),
            "case-space" => screen.Replace("Use Fable", "USE   Fable").Replace("Keep xhigh", "KEEP   XHIGH"),
            "wrapped-question" => screen.Replace("Fable 5.1 at", "Fable 5.1\n at"),
            _ => screen.Replace("to high effort", "to\n high effort")
        };
        var menu = ClaudeEffortPrompt.Parse(screen);
        menu.ShouldNotBeNull();
        menu.SameIdentity(CapturedMenu).ShouldBeTrue(menu.ToString());
        menu.Highlight.ShouldBe(ClaudeEffortOption.Keep);
    }

    [Test, Arguments("separate"), Arguments("equals"), Arguments("uppercase"), Arguments("duplicate"), Arguments("absent"), Arguments("prose"), Arguments("terminator")]
    public void Launch_effort_reader_preserves_explicit_intent(string row)
    {
        string[] args = row switch
        {
            "separate" => ["--effort", "high"], "equals" => ["--effort=high"],
            "uppercase" => ["--effort", "HIGH"], "duplicate" => ["--effort", "high", "--effort=high"],
            "prose" => ["--append-system-prompt", "text --effort high"],
            "terminator" => ["--", "--effort", "high"], _ => []
        };
        ClaudeEffortIntent.Read(args).ShouldBe(new(row is "absent" or "prose" or "terminator" ? null : "high"));
    }

    [Test, Arguments("low"), Arguments("medium"), Arguments("high"), Arguments("xhigh"), Arguments("max"), Arguments("switch"), Arguments("absent"), Arguments("equal")]
    public void Requested_effort_selects_the_matching_option(string row)
    {
        var menu = new ClaudeEffortMenu("Nimble 9?", "keep", "switch", row is "switch" or "absent" or "equal" ? "xhigh" : row,
            row == "high" ? "low" : row == "equal" ? "xhigh" : "high", ClaudeEffortOption.Switch);
        menu.Select(new(row == "absent" ? null : row == "switch" ? "high" : row == "equal" ? "xhigh" : row))
            .ShouldBe(row == "switch" ? ClaudeEffortOption.Switch : ClaudeEffortOption.Keep);
    }

    [Test, Arguments("missing"), Arguments("empty"), Arguments("unsupported"), Arguments("conflict"), Arguments("unmatched")]
    public async Task Ambiguous_or_unmatched_intent_types_nothing(string row)
    {
        var fake = new EffortTestScreen();
        string[] args = row switch { "missing" => ["--effort"], "empty" => ["--effort", ""],
            "unsupported" => ["--effort", "bogus"], "conflict" => ["--effort=high", "--effort=xhigh"], _ => ["--effort=max"] };
        var result = await fake.ResolveAsync(args);
        result.Cleared.ShouldBeFalse(fake.Evidence);
        fake.Writes.ShouldBeEmpty(fake.Evidence);
        fake.AppliedEffort.ShouldBeNull();
    }

    [Test, Arguments("Fable 5.1", "xhigh", "xhigh", 2, 1), Arguments("Nimble 9", "medium", "medium", 2, 1), Arguments("Fable 5.1", "xhigh", "high", 1, 2)]
    public async Task Requested_effort_is_applied(string model, string current, string requested, int highlight, int accepted)
    {
        var fake = new EffortTestScreen { Model = model, Current = current, Highlight = highlight };
        var result = await fake.ResolveAsync(["--effort", requested]);
        result.Cleared.ShouldBeTrue(fake.Evidence);
        fake.AppliedEffort.ShouldBe(requested, fake.Evidence);
        fake.AcceptedOption.ShouldBe(accepted);
        fake.Writes[0].Key.ShouldBe("j");
        fake.Writes.First(w => w.Key == "\r").Highlight.ShouldBe(accepted);
        ClaudeEffortPrompt.CurrentEffort(fake.Screen).ShouldBe(requested);
        fake.ClearObservations.ShouldBeGreaterThanOrEqualTo(2);
    }

    [Test, Arguments("immovable"), Arguments("missing"), Arguments("duplicate")]
    public async Task An_unmovable_wrong_highlight_withholds_Enter(string row)
    {
        var fake = new EffortTestScreen { Highlight = 2, MovesOn = null };
        if (row == "missing") fake.Highlight = 0;
        if (row == "duplicate") { fake.Highlight = 1; fake.Template = fake.Template.Replace("     Switch", "   > Switch"); }
        (await fake.ResolveAsync()).Cleared.ShouldBeFalse(fake.Evidence);
        fake.Writes.Select(w => w.Key).ShouldNotContain("\r", fake.Evidence);
        fake.AppliedEffort.ShouldBeNull();
    }

    [Test, Arguments("permission"), Arguments("different-effort")]
    public async Task A_changed_dialog_identity_stops_further_input(string row)
    {
        var fake = new EffortTestScreen { Highlight = 2 };
        var armed = false;
        fake.AfterWrite = (f, key) => { if (key == "j") armed = true; };
        fake.AfterSnapshot = f =>
        {
            if (!armed) return;
            armed = false;
            if (row == "permission") f.Override = "Do you want to proceed?\n1. Yes\n2. No";
            else f.Model = "Nimble 9";
        };
        var result = await fake.ResolveAsync();
        fake.Writes.Select(w => w.Key).ShouldBe(["j"], fake.Evidence);
        result.Cleared.ShouldBeFalse(fake.Evidence);
    }

    [Test]
    public async Task Generic_answering_cannot_confirm_an_effort_choice()
    {
        var fake = new EffortTestScreen();
        var result = await ClaudeBlockingPromptDetector.TryAnswerDetailedAsync(fake.SnapshotAsync, fake.WriteAsync,
            ClaudeBlockingPromptDetector.Detect(fake.Screen)!, TimeSpan.FromMilliseconds(100));
        result.Cleared.ShouldBeFalse();
        fake.Writes.ShouldBeEmpty();
    }

    [Test]
    public async Task Malformed_effort_remnants_do_not_count_as_clearance()
    {
        var fake = new EffortTestScreen();
        fake.AfterWrite = (f, key) => { if (key == "\r") f.Override = "Use Fable 5.1 at high effort by default?\n> Keep xhigh\n? for shortcuts"; };
        (await fake.ResolveAsync(budgetMs: 2200)).Cleared.ShouldBeFalse(fake.Evidence);
        fake.TokenWrites.ShouldBe(0);
    }

    [Test]
    public async Task Clearance_does_not_require_composer_chrome()
    {
        // The resolver's only job is "the dialog is gone and the screen has stopped moving". The
        // composer probe that follows is the positive proof that the composer accepts input, so a
        // hint bar the CLI might reword must not be able to fail every launch.
        var fake = new EffortTestScreen { HintBar = "" };
        var result = await fake.ResolveAsync();
        result.Cleared.ShouldBeTrue(fake.Evidence);
        fake.Writes.Select(w => w.Key).ShouldBe(["\r"], fake.Evidence);
        fake.TokenWrites.ShouldBe(0);
        fake.AppliedEffort.ShouldBe("xhigh");
        result.Detail.ShouldContain("two settled clear observations");
    }

    [Test, Arguments("exhausts"), Arguments("outlasts-budget")]
    public async Task An_unsettled_pair_never_clears_and_a_settled_pair_does(string row)
    {
        // "outlasts-budget" alternates with a permission modal on purpose: it parses as neither
        // dialog nor remnant, so an immediate-accept path for a "next modal" would clear on it.
        const string quiet = "> \n? for shortcuts";
        var alternate = row == "exhausts"
            ? "> \nSome output line\n? for shortcuts"
            : "Do you want to proceed?\n1. Yes\n2. No";
        var repeats = row == "exhausts" ? 10 : 100;
        var fake = new EffortTestScreen
        {
            Churn = [.. Enumerable.Range(0, repeats).SelectMany(_ => new[] { quiet, alternate })]
        };
        var atEnter = -1;
        fake.AfterWrite = (f, key) => { if (key == "\r" && atEnter < 0) atEnter = f.Snapshots; };
        var result = await fake.ResolveAsync(budgetMs: row == "exhausts" ? 8000 : 2600);
        fake.TokenWrites.ShouldBe(0, fake.Evidence);
        result.Detail.ShouldContain("Enter=1");
        if (row == "exhausts")
        {
            result.Cleared.ShouldBeTrue(fake.Evidence);
            (fake.Snapshots - atEnter).ShouldBeGreaterThanOrEqualTo(22,
                "the churn must be outlasted, never cleared through:\n" + fake.Evidence);
            result.Detail.ShouldContain("clear=2");
        }
        else
        {
            result.Cleared.ShouldBeFalse(fake.Evidence);
            result.Detail.ShouldContain("settle deadline exhausted");
            result.Detail.ShouldContain("last=unsettled");
        }
    }

    [Test]
    public async Task A_lone_ghost_title_still_blocks_and_is_named()
    {
        // A title row with no option rows is either an emulator/CLI defect to fail loudly on, or a
        // dialog mid-repaint the settle pair waits out. Neither may be typed into — and when it
        // blocks, the offending row is named so the next incident needs no diagnostic build.
        var fake = new EffortTestScreen();
        fake.AfterWrite = (f, key) =>
        {
            if (key == "\r")
                f.Override = "Fable 5.1 with xhigh effort · Claude Max\n────\n Use Fable 5.1 at high effort by default?\n> \n────\n? for shortcuts";
        };
        var result = await fake.ResolveAsync(budgetMs: 2600);
        result.Cleared.ShouldBeFalse(fake.Evidence);
        fake.Writes.Select(w => w.Key).ShouldBe(["\r"], fake.Evidence);
        foreach (var field in new[] { "Enter=1", "settle deadline exhausted", "clear=0", "composer=live",
                     "last=remnant:\"Use Fable 5.1 at high effort by default?\"" })
            result.Detail.ShouldContain(field);
        fake.TokenWrites.ShouldBe(0);
    }

    [Test]
    public async Task Settle_failure_detail_summarises_the_polls()
    {
        var fake = new EffortTestScreen { SwallowEnters = 100 };
        var result = await fake.ResolveAsync();
        result.Cleared.ShouldBeFalse(fake.Evidence);
        var summary = Regex.Match(result.Detail,
            @"Enter=3; settle deadline exhausted \[polls=(\d+) clear=0 last=parse composer=absent\]");
        summary.Success.ShouldBeTrue(result.Detail);
        int.Parse(summary.Groups[1].Value).ShouldBeGreaterThanOrEqualTo(40, result.Detail);
        result.Detail.ShouldEndWith("Inspect the effort picker and relaunch with a supported explicit effort.");
    }

    [Test]
    public async Task A_swallowed_Enter_is_retried_only_while_the_same_target_is_selected()
    {
        var fake = new EffortTestScreen { SwallowEnters = 1 };
        (await fake.ResolveAsync()).Cleared.ShouldBeTrue(fake.Evidence);
        fake.Writes.Count(w => w.Key == "\r").ShouldBe(2);
        fake.AppliedEffort.ShouldBe("xhigh");
    }

    [Test, Arguments("highlight"), Arguments("identity")]
    public async Task Retry_revalidates_the_target_and_withholds_later_Enter(string row)
    {
        var fake = new EffortTestScreen { SwallowEnters = 100 };
        fake.AfterWrite = (f, key) => { if (key != "\r") return;
            if (row == "highlight") f.Highlight = 2; else f.Model = "Nimble 9"; };
        (await fake.ResolveAsync()).Cleared.ShouldBeFalse(fake.Evidence);
        fake.Writes.Select(w => w.Key).ShouldBe(["\r"], fake.Evidence);
        fake.AppliedEffort.ShouldBeNull();
    }

    [Test, Arguments("\x1b[B"), Arguments("\x0e")]
    public async Task Navigation_candidates_are_observed_before_confirmation(string key)
    {
        var fake = new EffortTestScreen { Highlight = 2, MovesOn = key };
        (await fake.ResolveAsync()).Cleared.ShouldBeTrue(fake.Evidence);
        fake.AppliedEffort.ShouldBe("xhigh");
        fake.Writes.First(w => w.Key == "\r").Highlight.ShouldBe(1);
    }

    [Test]
    public async Task Retries_respect_settle_and_attempt_limits()
    {
        var fake = new EffortTestScreen { SwallowEnters = 100 };
        using var cts = new CancellationTokenSource();
        var task = fake.ResolveAsync(budgetMs: 7000, ct: cts.Token);
        try
        {
            (await Task.WhenAny(task, Task.Delay(9000))).ShouldBe(task, "operation completed before watchdog");
            (await task).Cleared.ShouldBeFalse();
            var enters = fake.Writes.Where(w => w.Key == "\r").ToArray();
            enters.Length.ShouldBe(3);
            // Task.Delay and this Stopwatch are different clocks; on Windows the timer can
            // complete one 15.6 ms tick before the stopwatch reaches the settle time.
            enters[0].At.TotalMilliseconds.ShouldBeGreaterThanOrEqualTo(1500 - 16);
            for (var i = 1; i < enters.Length; i++) (enters[i].At - enters[i - 1].At).TotalMilliseconds.ShouldBeGreaterThanOrEqualTo(1500);
        }
        finally { await cts.CancelAsync(); try { await task; } catch (OperationCanceledException) { } }
    }

    [Test, Arguments("1. Yes"), Arguments("2. No"), Arguments("Enter to confirm"), Arguments("Esc to cancel"), Arguments("")]
    public void Legacy_choice_markers_keep_their_existing_classification(string marker) =>
        ((ClaudeBlockingPromptKind?)ClaudeBlockingPromptDetector.Detect("Choose an option?\n" + marker)?.Kind)
            .ShouldBe(marker == "" ? null : ClaudeBlockingPromptKind.Choice);

    [Test, Arguments("model"), Arguments("effort"), Arguments("keep"), Arguments("switch"), Arguments("prose"), Arguments("fences"), Arguments("model-list"), Arguments("effort-list"), Arguments("permission")]
    public async Task Unrelated_or_inconsistent_screens_are_not_effort_choices(string row)
    {
        var screen = EffortTestScreen.Capture(0);
        screen = row switch
        {
            "model" => screen.Replace("Switch Fable", "Switch Nimble"),
            "effort" => screen.Replace("to high effort", "to medium effort"),
            "keep" => screen.Replace("> Keep xhigh", ""), "switch" => screen.Replace("Switch Fable 5.1 to high effort", ""),
            "prose" => "The question is Use Fable 5.1 at high effort by default? Keep xhigh and Switch Fable 5.1 to high effort are labels.",
            "fences" => "```\nUse Fable 5.1 at high effort by default?\n```\n```\n> Keep xhigh\nSwitch Fable 5.1 to high effort\n```",
            "permission" => "Do you want to proceed?\n1. Yes",
            _ => "/" + row + "\n> high\n low\nEnter to confirm"
        };
        var prompt = ClaudeBlockingPromptDetector.Detect(screen);
        prompt?.Kind.ShouldNotBe(ClaudeBlockingPromptKind.EffortChoice);
        if (row.EndsWith("list")) prompt!.Kind.ShouldBe(ClaudeBlockingPromptKind.Choice);
        if (row == "permission") prompt!.Kind.ShouldBe(ClaudeBlockingPromptKind.ToolPermission);
        var writes = new List<string>();
        (await ClaudeEffortPrompt.ResolveAsync(_ => Task.FromResult(screen), (k, _) => { writes.Add(k); return Task.CompletedTask; },
            new("xhigh"), TimeSpan.FromMilliseconds(100), CancellationToken.None)).Cleared.ShouldBeFalse();
        writes.ShouldBeEmpty();
    }

    // CARD-0453: Claude Code 2.1.327 serves the dialog copy per cohort ({model}/{from}/{to}
    // substituted, optional title and labels, cancelFirst row order) and falls back to built-in
    // copy. The dialog is recognised by its structure, not by one cohort's sentence.
    [Test, Arguments("cancel-first"), Arguments("confirm-first")]
    public void C0453_built_in_copy_is_an_effort_choice(string order)
    {
        var screen = EffortTestScreen.BuiltIn(order == "cancel-first").Screen;
        var detected = ClaudeBlockingPromptDetector.Detect(screen);
        detected.ShouldNotBeNull(screen);
        detected.Kind.ShouldBe(ClaudeBlockingPromptKind.EffortChoice);
        detected.Title.ShouldContain("Switch your default effort to high?");
        var menu = ClaudeEffortPrompt.Parse(screen);
        menu.ShouldNotBeNull(screen);
        menu.Current.ShouldBe("xhigh");
        menu.Suggested.ShouldBe("high");
        menu.Highlight.ShouldBe(order == "cancel-first" ? ClaudeEffortOption.Keep : ClaudeEffortOption.Switch);
    }

    [Test, Arguments("cancel-first", "xhigh"), Arguments("confirm-first", "xhigh"), Arguments("confirm-first", "absent"),
     Arguments("cancel-first", "high")]
    public async Task C0453_built_in_copy_is_answered_with_the_launch_effort(string order, string requested)
    {
        var fake = EffortTestScreen.BuiltIn(order == "cancel-first");
        var result = await fake.ResolveAsync(requested == "absent" ? [] : ["--effort", requested]);
        result.Cleared.ShouldBeTrue(fake.Evidence);
        var expected = requested == "absent" ? "xhigh" : requested;
        fake.AppliedEffort.ShouldBe(expected, fake.Evidence);
        fake.AcceptedOption.ShouldBe(expected == "xhigh" ? 1 : 2);
        fake.Writes.Count(w => w.Key == "\r").ShouldBe(1, fake.Evidence);
        fake.TokenWrites.ShouldBe(0);
    }

    [Test, Arguments("model-default"), Arguments("auto-mode"), Arguments("browser"), Arguments("two-keeps"), Arguments("no-keep"),
     Arguments("same-effort"), Arguments("third-option"), Arguments("title-other-effort"), Arguments("title-without-effort"),
     Arguments("foreign-name")]
    public async Task C0453_look_alike_dialogs_are_not_answered(string row)
    {
        var frame = EffortTestScreen.BuiltInCopy(cancelFirst: true);
        const string options = "   > No, keep xhigh\n     Yes, use high effort by default";
        var screen = row switch
        {
            "model-default" => frame.Replace("Switch your default effort to high?", "Switch your default model to Fable 5.1?")
                .Replace(options, "   > No, keep Opus 5\n     Yes, use Fable 5.1 by default"),
            "auto-mode" => frame.Replace("Switch your default effort to high?", "Make auto mode your default permission mode?")
                .Replace(options, "   > No, keep default\n     Yes, set auto mode as my default permission mode"),
            "browser" => frame.Replace("Switch your default effort to high?", "Use the Claude in Chrome extension?")
                .Replace(options, "   > No, keep browser tools off\n     Yes, use my browser"),
            "two-keeps" => frame.Replace(options, "   > No, keep xhigh\n     Yes, keep high effort"),
            "no-keep" => frame.Replace(options, "   > Stay on xhigh\n     Yes, use high effort by default"),
            "same-effort" => frame.Replace(options, "   > No, keep high\n     Yes, use high effort by default"),
            "third-option" => frame.Replace(options, options + "\n     Yes, use medium effort by default"),
            "title-other-effort" => frame.Replace("Switch your default effort to high?", "Switch your default effort to medium?"),
            "title-without-effort" => frame.Replace("Switch your default effort to high?", "Change your defaults?"),
            _ => frame.Replace("Yes, use high effort by default", "Yes, use Nimble 9 at high effort by default")
        };
        screen.ShouldNotBe(frame);
        ClaudeEffortPrompt.Parse(screen).ShouldBeNull(screen);
        ClaudeBlockingPromptDetector.Detect(screen)?.Kind.ShouldNotBe(ClaudeBlockingPromptKind.EffortChoice);
        var writes = new List<string>();
        var result = await ClaudeEffortPrompt.ResolveAsync(_ => Task.FromResult(screen),
            (k, _) => { writes.Add(k); return Task.CompletedTask; }, new("xhigh"), TimeSpan.FromMilliseconds(100), CancellationToken.None);
        result.Cleared.ShouldBeFalse();
        result.Detail.ShouldContain("no complete effort dialog");
        writes.ShouldBeEmpty();
    }

    [Test]
    public async Task C0453_a_ghost_built_in_title_still_blocks_and_is_named()
    {
        var fake = EffortTestScreen.BuiltIn(cancelFirst: true);
        fake.AfterWrite = (f, key) =>
        {
            if (key == "\r")
                f.Override = "Fable 5.1 with xhigh effort · Claude Max\n────\n Switch your default effort to high?\n> \n────\n? for shortcuts";
        };
        var result = await fake.ResolveAsync(budgetMs: 2600);
        result.Cleared.ShouldBeFalse(fake.Evidence);
        fake.Writes.Select(w => w.Key).ShouldBe(["\r"], fake.Evidence);
        result.Detail.ShouldContain("last=remnant:\"Switch your default effort to high?\"");
        fake.TokenWrites.ShouldBe(0);
    }
}
