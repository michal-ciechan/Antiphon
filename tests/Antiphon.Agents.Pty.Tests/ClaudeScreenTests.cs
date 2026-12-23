using Antiphon.Agents.Pty;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Pty.Tests;

/// <summary>
/// Separating the TUI's animating chrome from its content — the thing that makes "has the screen
/// settled?" answerable at all. Fixtures are real screen shapes captured from the live CLI while
/// debugging the delegation E2E.
/// </summary>
[Category("Unit")]
public class ClaudeScreenTests
{
    [Test]
    public void two_frames_that_differ_only_by_the_spinner_are_the_same_content()
    {
        // The headline case. The spinner glyph AND the verb both change every frame — the verb is
        // chosen at random ("Inferring", "Scurrying", "Cultivating"), so matching words is hopeless
        // and the shape has to carry it. Without this, no two snapshots are ever equal and a
        // settle-detector can never fire.
        const string frameOne = """
            ● Write(step1.txt)
              ⎿  Wrote 1 line to step1.txt
            ✻ Cultivating… (4s · ↓ 126 tokens)
            """;
        const string frameTwo = """
            ● Write(step1.txt)
              ⎿  Wrote 1 line to step1.txt
            ✽ Scurrying… (9s · ↓ 512 tokens)
            """;

        ClaudeScreen.IsSettled(frameOne, frameTwo).ShouldBeTrue();
    }

    [Test]
    public void a_frame_with_new_content_is_not_settled()
    {
        // The other half: stripping must not be so aggressive that real output vanishes, or the
        // detector reports "finished" while the model is still writing.
        const string before = """
            ● Write(step1.txt)
            ✻ Cultivating… (4s · ↓ 126 tokens)
            """;
        const string after = """
            ● Write(step1.txt)
            ● Created step1.txt with the single line ANTIPHON-STEP-ONE-OK.
            ✽ Scurrying… (9s · ↓ 512 tokens)
            """;

        ClaudeScreen.IsSettled(before, after).ShouldBeFalse();
    }

    [Test]
    public void an_elapsed_counter_beside_real_content_is_dropped_but_the_content_survives()
    {
        var stable = ClaudeScreen.Stable("● Listing 1 directory… (21s · ↓ 619 tokens)");

        stable.ShouldContain("Listing 1 directory");
        stable.ShouldNotContain("21s");
        stable.ShouldNotContain("619");
    }

    [Test]
    public void hint_bars_are_chrome_and_are_dropped()
    {
        var stable = ClaudeScreen.Stable("""
            ● Done, no issues.
              ⏵⏵ bypass permissions on (shift+tab to cycle)                    ◉ xhigh · /effort
            """);

        stable.ShouldContain("Done, no issues.");
        stable.ShouldNotContain("bypass permissions");
    }

    [Test]
    public void box_drawing_is_dropped()
    {
        ClaudeScreen.Stable("────────────────────────────────").Trim().ShouldBeEmpty();
    }

    [Test]
    public void working_is_the_interrupt_hint_only()
    {
        // An elapsed counter also appears on COMPLETED tool annotations that never leave the
        // screen, so keying on it makes every turn look like it runs forever — the bug that made
        // the first three E2E attempts time out.
        ClaudeScreen.IsWorking("✻ Cultivating… (4s) · esc to interrupt").ShouldBeTrue();
        ClaudeScreen.IsWorking("● Listing 1 directory… (21s · ↓ 619 tokens)").ShouldBeFalse();
        ClaudeScreen.IsWorking("● Done, no issues.").ShouldBeFalse();
    }

    [Test]
    public void the_live_composer_is_recognised()
    {
        ClaudeScreen.ComposerIsLive("❯ Try \"create a util logging.py that...\"\n  ? for shortcuts")
            .ShouldBeTrue();
        ClaudeScreen.ComposerIsLive("✻ Cultivating…").ShouldBeFalse();
    }

    // Claude 2.1.280, UnixPty, 120x40. While Bash runs, the interrupt hint replaces "? for shortcuts".
    private const string WorkingFooter = "  ⏸ manual mode on · esc to interrupt · ← for agents";

    private static string Box(string text)
    {
        var rule = new string('─', 120);
        return $"{rule}\n❯\u00a0{text}\n{rule}\n";
    }

    [Test]
    public void C1517_WorkingManualModeFooterIdentifiesTheComposer()
    {
        var working = Box("") + WorkingFooter;

        ClaudeScreen.IsWorking(working).ShouldBeTrue();
        ClaudeScreen.TryReadComposer(working, out var content).ShouldBeTrue();
        content.ShouldBeEmpty();

        var draft = Box("draft") + WorkingFooter.Replace(' ', '\u00a0');
        ClaudeScreen.TryReadComposer(draft, out content).ShouldBeTrue();
        content.ShouldBe("draft");
        ClaudeScreen.TryReadComposer(Box("") + "Earlier: " + WorkingFooter, out _).ShouldBeFalse();
        ClaudeScreen.TryReadComposer(working + "\n1. Yes, proceed", out _).ShouldBeFalse();
    }

    [Test]
    [Arguments("1. Yes, keep plan mode on\n", "")]
    [Arguments("", "\n1. Yes, keep plan mode on")]
    [Arguments("● I left plan mode on.\n", "")]
    [Arguments("\n", "")]
    public void C1517_WorkingFooterMustBeAloneDirectlyBelowTheBox(string before, string after)
    {
        ClaudeScreen.TryReadComposer(Box("") + before + WorkingFooter + after, out _).ShouldBeFalse();
    }

    [Test]
    [Arguments(WorkingFooter + "  1. Yes, keep plan mode on")]
    [Arguments("? for shortcuts" + WorkingFooter)]
    [Arguments("界" + WorkingFooter + "  high effort")]
    [Arguments(WorkingFooter + "界  usage limit")]
    [Arguments("⏸\u00a0manual\u00a0mode\u00a0on · shift+tab to cycle")]
    [Arguments("⏸ manu界al mode on · accept edits on")]
    [Arguments("manual mode on · auto-compact")]
    [Arguments("bypass permissions on · esc to interrupt · ← for agents")]
    public void C1517_MixedWorkingFooterCannotPassAsALegacyHint(string row)
    {
        ClaudeScreen.TryReadComposer(Box("") + row, out _).ShouldBeFalse();
    }

    [Test]
    public void C1517_AnsiRemnantsInWorkingFooterCannotPassAsShortcuts()
    {
        var shortcuts = Box("") + "? for shortcuts";
        ClaudeScreen.TryReadComposer(shortcuts, out _).ShouldBeTrue();
        var damaged = WorkingFooter.Replace("mode", "\u001b[31mmode\u001b[0m");
        ClaudeScreen.TryReadComposer(shortcuts + damaged, out _).ShouldBeFalse();
    }

    // After an unreadable box, the dialog guard checks a spinner-prefixed last row on its own.
    [Test]
    [Arguments("✻" + WorkingFooter + "  1. Yes, keep plan mode on")]
    [Arguments("✢ manual mode on · esc to interrupt · ← for agents")]
    [Arguments("· esc to interrupt · ← for agents  ? for shortcuts")]
    public void C1517_MixedWorkingFooterCannotDoubleAsASpinner(string last)
    {
        ClaudeScreen.TryReadComposer(Box("") + last, out _).ShouldBeFalse();
        ClaudeScreen.IsWorking(last).ShouldBeFalse();
    }

    [Test]
    [Arguments("? for shortcuts" + WorkingFooter)]
    [Arguments(WorkingFooter + "  bypass permissions on")]
    public void C1517_MixedWorkingFooterCannotEstablishALiveComposer(string last)
    {
        ClaudeScreen.ComposerIsLive(Box("") + last).ShouldBeFalse();
    }

    [Test]
    [Arguments("│", "│")]
    [Arguments("\n││", "││")]
    public void C1517_PlainComposerKeepsLiteralBars(string draft, string expected)
    {
        ClaudeScreen.TryReadComposer(Box(draft) + WorkingFooter, out var content).ShouldBeTrue();
        content.ShouldBe(expected);
        ClaudeScreen.ComposerContentIsEmpty(content).ShouldBeFalse();
    }

    [Test]
    public void C1517_RoundedComposerStripsOnlyTheOuterBars()
    {
        const string box = "╭──────────╮\n│ ❯       ││\n╰──────────╯\n";
        ClaudeScreen.TryReadComposer(box + WorkingFooter + "\n  ", out var content).ShouldBeTrue();
        content.ShouldBe("│");
        ClaudeScreen.ComposerContentIsEmpty(content).ShouldBeFalse();
    }

    [Test]
    [Arguments("│ ❯       │")] // The draft bar remains in column eleven after column twelve was erased.
    [Arguments("  ❯        │")]
    [Arguments("  ❯")]
    [Arguments(" │ ❯        │")]
    [Arguments("│ ❯         │")]
    [Arguments("│ ❯        │\n│         │")]
    [Arguments("│ ❯        │\n           │")]
    [Arguments("│ ❯        │\n│")]
    [Arguments("│ ❯        │\n")]
    public void C1517_RoundedComposerNeedsAlignedSidesOnEveryRow(string body)
    {
        var box = $"╭──────────╮\n{body}\n╰──────────╯\n";
        ClaudeScreen.TryReadComposer(box + WorkingFooter, out _).ShouldBeFalse();
    }

    [Test]
    [Arguments("╰──────────╯")]
    [Arguments("  ────────────")]
    public void C1517_RoundedComposerNeedsMatchingRules(string bottom)
    {
        const string box = "  ╭──────────╮\n  │ ❯        │\n  │         ││\n";
        ClaudeScreen.TryReadComposer(box + "  ╰──────────╯\n" + WorkingFooter, out var draft).ShouldBeTrue();
        draft.ShouldBe("│");
        ClaudeScreen.TryReadComposer(box + bottom + "\n" + WorkingFooter, out _).ShouldBeFalse();
    }

    [Test]
    [Arguments("")]
    [Arguments("   ")]
    public void empty_input_is_handled(string screen)
    {
        ClaudeScreen.Stable(screen).Trim().ShouldBeEmpty();
        ClaudeScreen.IsWorking(screen).ShouldBeFalse();
    }
}
