using Antiphon.Agents.Pty;
using Shouldly;
using TUnit.Core;
using static Antiphon.Agents.Pty.Tests.C2742OverflowedComposerFixtures;

namespace Antiphon.Agents.Pty.Tests;

/// <summary>
/// CARD-2742 S1 (V-13..V-17): a Claude draft taller than the screen reads as an occupied composer,
/// so the guarded Enter can finish it. V-14..V-17 are controls: the shapes that must stay as they are.
/// </summary>
public class C2742OverflowedComposerTests
{
    // V-13. Red before S1: Unknown, so every guarded key, Enter included, was refused.
    [Test]
    public void C2742_Final_d88c021e_screen_reads_clear_with_an_occupied_box()
    {
        ClaudeDialogObservation.Observe(FinalFrame).State.ShouldBe(ClaudeDialogState.Clear);

        ClaudeScreen.TryReadOverflowedComposer(FinalFrame, out var tail).ShouldBeTrue();
        ClaudeScreen.ComposerContentIsEmpty(tail).ShouldBeFalse();
        tail.ShouldEndWith("[antiphon-task:ffffffff]");
        // The shared reader is unchanged: an older server still reads this box as unreadable.
        ClaudeScreen.TryReadComposer(FinalFrame, out _).ShouldBeFalse();
    }

    // V-14 (control). The collapsed first paste keeps its ordinary reading.
    [Test]
    public void C2742_Placeholder_frame_reads_as_before()
    {
        ClaudeDialogObservation.Observe(PlaceholderFrame).State.ShouldBe(ClaudeDialogState.Clear);
        ClaudeScreen.TryReadComposer(PlaceholderFrame, out var content).ShouldBeTrue();
        content.ShouldBe("[Pasted text #1 +69 lines]");
        ClaudeScreen.TryReadOverflowedComposer(PlaceholderFrame, out _).ShouldBeFalse();
    }

    // V-15 (control). A dialog above the chrome is never read as the draft, as drawn or indented
    // like the draft's own rows.
    [Test]
    public void C2742_Overflowed_body_under_a_dialog_is_not_clear()
    {
        var (body, chrome) = SplitFinalFrame();
        foreach (var (label, dialog) in ClaudeDialogObservationTests.DialogFixtures())
        {
            var rows = dialog.ReplaceLineEndings("\n").Split('\n');
            var indented = rows.Select(r => "  " + r).ToArray();
            foreach (var (shape, spliced) in new[] { ("drawn", rows), ("indented", indented) })
            {
                var screen = string.Join('\n', body.Concat(spliced).Concat(chrome));
                ClaudeDialogObservation.Observe(screen).State
                    .ShouldNotBe(ClaudeDialogState.Clear, $"{label} ({shape})");
            }
        }
    }

    [Test]
    public void C2742_Overflowed_body_above_a_slash_palette_is_not_clear()
    {
        var (body, chrome) = SplitFinalFrame();
        var screen = string.Join('\n', body.Append(chrome[0]).Append("> /clear  Clear conversation"));

        ClaudeScreen.TryReadHighlightedSlashCommand(screen, out var command).ShouldBeTrue();
        command.ShouldBe("/clear");
        ClaudeDialogObservation.Observe(screen).State.ShouldNotBe(ClaudeDialogState.Clear);
        ClaudeScreen.TryReadOverflowedComposer(screen, out _).ShouldBeFalse();
    }

    [Test]
    public void C2742_Overflow_requires_three_non_blank_indented_rows()
    {
        var (_, chrome) = SplitFinalFrame();
        var two = "  first\n\n  second\n" + string.Join('\n', chrome);
        ClaudeScreen.TryReadOverflowedComposer(two, out _).ShouldBeFalse();
        ClaudeDialogObservation.Observe(two).State.ShouldBe(ClaudeDialogState.Unknown);

        var three = "  another\n" + two;
        ClaudeScreen.TryReadOverflowedComposer(three, out _).ShouldBeTrue();
        ClaudeDialogObservation.Observe(three).State.ShouldBe(ClaudeDialogState.Clear);
    }

    // V-16 (control). Without a recognised hint row under the bottom rule the box is not live.
    [Test]
    public void C2742_Overflow_without_a_hint_row_stays_unknown()
    {
        var (body, chrome) = SplitFinalFrame();
        var screen = string.Join('\n', body.Append(chrome[0]));

        ClaudeScreen.TryReadOverflowedComposer(screen, out _).ShouldBeFalse();
        ClaudeDialogObservation.Observe(screen).State.ShouldBe(ClaudeDialogState.Unknown);
    }

    // V-17 (control). Conversation, a prompt glyph or another rule disqualifies the tail.
    [Test]
    public void C2742_Rows_without_the_composer_indent_stay_unknown()
    {
        var (body, chrome) = SplitFinalFrame();
        foreach (var (label, row) in new[]
        {
            ("column 0", "⏺ Review finished."),
            ("prompt glyph", "  ❯ [Pasted text #1 +69 lines]"),
            ("ascii prompt", "  > earlier message"),
            ("indented rule", "  " + chrome[0]),
        })
        {
            var rows = body.ToArray();
            rows[6] = row;
            var screen = string.Join('\n', rows.Concat(chrome));
            ClaudeScreen.TryReadOverflowedComposer(screen, out _).ShouldBeFalse(label);
            ClaudeDialogObservation.Observe(screen).State.ShouldBe(ClaudeDialogState.Unknown, label);
        }
    }
}
