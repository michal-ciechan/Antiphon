using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Pty.Tests;

/// <summary>
/// CARD-2437: codex-cli 0.177.4 draws the composer between two full-width <c>─</c> rules, with the
/// model footer and the agents/shortcuts row below the lower rule. The measured idle grid
/// (<see cref="CodexStartupFixtures.V0177Idle"/>, provenance in v0177-provenance.md) kept the real
/// boot canary's ready gate at Unknown for 60 s. Every variant below that is not the measured grid
/// says "derived" in its message.
/// </summary>
[Category("Unit")]
public sealed class CodexV0177StartupTests
{
    private static readonly string Rule = new('─', 120);
    private const string IdleComposer = "› Ask Codex to do anything";
    private const string Pointer = "[antiphon-task:2437abcd] role=Code tier=High workspace=Worktree YOUR BRIEF IS NOT IN THIS MESSAGE.";

    [Test]
    public void Codex_0177_measured_ruled_composer_idle_grid_is_ready()
    {
        var grid = CodexStartupFixtures.V0177Idle;
        grid.ShouldContain("OpenAI Codex (v0.177.4)");
        grid.Split('\n').Length.ShouldBe(30, "the measured grid keeps all 30 rows");
        grid.ShouldContain(Rule + "\n" + IdleComposer + "\n" + Rule + "\n  GPT-6.2-Sol high · ");

        var observation = CodexStartupScreen.Classify(grid, CodexStartupFixtures.V0177IdleAnsi);
        observation.Reason.ShouldBe(CodexStartupReason.Ready, "measured 0.177.4 idle grid");
        observation.IsReady.ShouldBeTrue();
        observation.NormalizedRegion.ShouldStartWith("GPT-6.2-Sol high\n" + IdleComposer + "\nGPT-6.2-Sol high · ");
        observation.NormalizedRegion.ShouldNotContain("─");
        observation.NormalizedRegion.ShouldNotContain("for agents");
        CodexStartupScreen.IsLiveSession(grid).ShouldBeTrue();

        // The raw stream from the first byte replays through the production TerminalScreen to a grid
        // the gate reads the same way.
        var screen = new TerminalScreen(120, 30);
        screen.Feed(CodexStartupFixtures.V0177IdleAnsi);
        var replay = CodexStartupScreen.Classify(screen.GetScreenText(), CodexStartupFixtures.V0177IdleAnsi);
        replay.Reason.ShouldBe(CodexStartupReason.Ready, "replayed measured 0.177.4 stream");
        replay.NormalizedRegion.ShouldBe(observation.NormalizedRegion);
    }

    [Test]
    public void Codex_0177_production_home_and_new_slug_variants_are_ready()
    {
        var grid = CodexStartupFixtures.V0177Idle;
        var shortcuts = Row(grid, "for shortcuts");
        var noChip = grid.Replace(shortcuts, "  ← for agents · ? for shortcuts", StringComparison.Ordinal);
        noChip.ShouldNotContain("f2 to view");
        CodexStartupScreen.Classify(noChip).Reason.ShouldBe(CodexStartupReason.Ready,
            "derived: a /state/codex home raises no PATH-alias warning chip");

        var astra = noChip.Replace("GPT-6.2-Sol high · ", "GPT-6.3-Astra xhigh · ", StringComparison.Ordinal);
        var astraObs = CodexStartupScreen.Classify(astra);
        astraObs.Reason.ShouldBe(CodexStartupReason.Ready, "derived: gpt-6.3-astra at Frontier effort");
        astraObs.NormalizedRegion.ShouldStartWith("GPT-6.3-Astra xhigh\n");

        var blank = grid.Replace(IdleComposer, "›", StringComparison.Ordinal);
        CodexStartupScreen.Classify(blank).Reason.ShouldBe(CodexStartupReason.Ready, "derived: empty composer between the rules");

        // The previous versions' grids stay ready.
        CodexStartupScreen.Classify(CodexStartupFixtures.V0160Idle).Reason.ShouldBe(CodexStartupReason.Ready, "0.160 measured idle");
        CodexStartupScreen.Classify(Unruled(noChip)).Reason.ShouldBe(CodexStartupReason.Ready,
            "derived: the same grid without rules is the 0.170 layout");
    }

    [Test]
    public void Codex_0177_ruled_layout_fails_closed()
    {
        var grid = CodexStartupFixtures.V0177Idle;
        var rules = grid.Split('\n').Count(line => line == Rule);
        rules.ShouldBe(2, "measured: one full-width rule over the composer and one under it");

        NotReady(grid.Replace(Rule + "\n" + IdleComposer, IdleComposer, StringComparison.Ordinal),
            "derived: bottom rule without a top rule over the composer");
        NotReady(grid.Replace(IdleComposer + "\n" + Rule, IdleComposer + "\n" + Rule + "\n" + Rule, StringComparison.Ordinal),
            "derived: two stacked rules under the composer");
        NotReady(grid.Replace(IdleComposer + "\n" + Rule, IdleComposer + "\n" + Rule[..50] + " x " + Rule[..50], StringComparison.Ordinal),
            "derived: a rule row with text in it is not a rule");
        NotReady(grid.Replace(Rule + "\n  GPT-", Rule + "\n  something else\n  GPT-", StringComparison.Ordinal),
            "derived: an unknown row between the lower rule and the footer");
        NotReady(grid.Replace(IdleComposer, "› " + Pointer, StringComparison.Ordinal),
            "derived: a non-idle composer is not ready");
        NotReady(grid.Replace(IdleComposer, "  Ask Codex to do anything", StringComparison.Ordinal),
            "derived: no composer glyph between the rules");
        NotReady(grid.Replace("\n" + Row(grid, "GPT-6.2-Sol high · "), "", StringComparison.Ordinal),
            "derived: no model footer under the lower rule");
    }

    [Test]
    public void Codex_0177_pointer_between_the_rules_is_whole_composer_evidence()
    {
        var grid = CodexStartupFixtures.V0177Idle;
        var shortcuts = Row(grid, "for shortcuts");
        var chipOnly = new string(' ', shortcuts.IndexOf('⚠')) + shortcuts[shortcuts.IndexOf('⚠')..];

        // Derived from the measured idle grid until the canary's typed capture replaces it.
        var typed = grid.Replace(IdleComposer, "› " + Pointer, StringComparison.Ordinal);
        foreach (var (screen, label) in new[]
                 {
                     (typed, "derived: shortcuts row kept"),
                     (typed.Replace(shortcuts, chipOnly, StringComparison.Ordinal), "derived: chip-only row"),
                     (typed.Replace("\n" + shortcuts, "", StringComparison.Ordinal), "derived: nothing under the footer"),
                 })
        {
            CodexPointerComposerEvidence.IsComplete(screen, Pointer).ShouldBeTrue(label);
            CodexPointerComposerEvidence.MatchingPrefixLength(screen, Pointer).ShouldBe(Compact(Pointer), label);
        }

        const string wrappedPointer = "[antiphon-task:2437abcd] role=Code tier=High workspace=Worktree YOUR BRIEF IS NOT IN THIS MESSAGE. "
            + "Read it in full before you do anything else: '.antiphon/inbox/2437abcd-0000-4000-8000-000000000000.md' Everything you need is there.";
        var wrapped = grid.Replace(IdleComposer,
            "› [antiphon-task:2437abcd] role=Code tier=High workspace=Worktree YOUR BRIEF IS NOT IN THIS MESSAGE. Read it in full before\n"
            + "  you do anything else: '.antiphon/inbox/2437abcd-0000-4000-8000-000000000000.md' Everything you need is there.",
            StringComparison.Ordinal);
        CodexPointerComposerEvidence.IsComplete(wrapped, wrappedPointer).ShouldBeTrue("derived: wrapped pointer between the rules");

        CodexPointerComposerEvidence.IsComplete(grid, Pointer).ShouldBeFalse("measured idle grid has no pointer");
        CodexPointerComposerEvidence.MatchingPrefixLength(grid, Pointer).ShouldBe(0);
        var noTopRule = typed.Replace(Rule + "\n› ", "› ", StringComparison.Ordinal);
        CodexPointerComposerEvidence.IsComplete(noTopRule, Pointer).ShouldBeFalse("derived: no top rule over the composer");
        var history = typed.Replace(Rule + "\n› " + Pointer + "\n" + Rule,
            "› " + Pointer + "\n" + Rule + "\n›\n" + Rule, StringComparison.Ordinal);
        CodexPointerComposerEvidence.IsComplete(history, Pointer)
            .ShouldBeFalse("derived: a pointer above the ruled composer is history, not the composer");
    }

    // The boot pointer the canary typed in session 17372e0f (measured; whitespace is not compared).
    private const string MeasuredPointer = "[antiphon-task:ae78dd17] role=Code tier=High workspace=Worktree Codex boot canary "
        + "[antiphon-task:ae78dd17] YOUR BRIEF IS NOT IN THIS MESSAGE. It is 59 characters — too long to type into a terminal "
        + "without the transport dropping part of it, so it was written out instead. Read it in full before you do anything else: "
        + "'.antiphon/inbox/ae78dd17-add2-4f0c-9b64-8af1fd41d17c.md' Everything you need is there. Do not start from this summary. "
        + "--- how to report back --- The full reporting contract is in the brief above — read it there. Your final message is the "
        + "entire report the caller receives. Close with the `--- next stage ---` block above the token. [antiphon-task:ae78dd17]";

    [Test]
    public void Codex_0177_measured_gpt_6_3_astra_boot_pointer_screens()
    {
        var idle = CodexStartupScreen.Classify(CodexStartupFixtures.V0177AstraIdle);
        idle.Reason.ShouldBe(CodexStartupReason.Ready, "measured 0.177.4 gpt-6.3-astra idle");
        idle.NormalizedRegion.ShouldStartWith("GPT-6.3-Astra high\n" + IdleComposer + "\nGPT-6.3-Astra high · ");

        var consumed = CodexStartupFixtures.V0177AstraConsumed;
        Row(consumed, "f2 to view").Trim().ShouldBe("⚠ 1 warning · f2 to view", "measured: chip-only row with text typed");
        CodexPointerComposerEvidence.IsComplete(consumed, MeasuredPointer).ShouldBeTrue("measured whole pointer between the rules");
        CodexPointerComposerEvidence.MatchingPrefixLength(consumed, MeasuredPointer).ShouldBe(Compact(MeasuredPointer));
        CodexStartupScreen.Classify(consumed).IsReady.ShouldBeFalse("a composer holding the pointer is not idle");

        var typed = CodexStartupFixtures.V0177AstraTyped;
        CodexPointerComposerEvidence.IsComplete(typed, MeasuredPointer).ShouldBeFalse("measured partial pointer");
        var typedPrefix = MeasuredPointer[..(MeasuredPointer.IndexOf("terminal withou", StringComparison.Ordinal) + "terminal withou".Length)];
        CodexPointerComposerEvidence.MatchingPrefixLength(typed, MeasuredPointer).ShouldBe(Compact(typedPrefix));

        var done = CodexStartupFixtures.V0177AstraDone;
        done.ShouldContain("local stub response");
        var doneObs = CodexStartupScreen.Classify(done);
        doneObs.Reason.ShouldBe(CodexStartupReason.Ready, "measured: idle ruled composer after the turn");
        doneObs.NormalizedRegion.ShouldContain(IdleComposer);
        CodexPointerComposerEvidence.IsComplete(done, MeasuredPointer).ShouldBeFalse("the pointer is history above the composer now");
        CodexPointerComposerEvidence.MatchingPrefixLength(done, MeasuredPointer).ShouldBe(0);
    }

    private static void NotReady(string screen, string label)
    {
        var observation = CodexStartupScreen.Classify(screen);
        observation.IsReady.ShouldBeFalse(label);
        observation.Reason.ShouldBe(CodexStartupReason.Unknown, label);
    }

    private static string Row(string grid, string marker) =>
        grid.Split('\n').Single(line => line.Contains(marker, StringComparison.Ordinal));

    private static string Unruled(string grid) =>
        grid.Replace(Rule + "\n" + IdleComposer + "\n" + Rule + "\n", "\n" + IdleComposer + "\n\n", StringComparison.Ordinal);

    private static int Compact(string text) => text.Count(c => !char.IsWhiteSpace(c));
}
