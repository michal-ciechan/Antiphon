namespace Antiphon.Agents.Pty.Tests;

/// <summary>
/// CARD-2742 S1: two screens of session d88c021e (Claude Code 2.1.327, 120x30), rendered by the
/// investigation's appendix replay (production <see cref="Antiphon.Agents.Pty.TerminalScreen"/>, frames split at the
/// cursor-show that closes each render) from the runner's ANSI log. Only the rendered text is kept:
/// task id 6233c92f is masked as ffffffff (same width), trailing blanks and blank rows are trimmed,
/// and the prompt row keeps Claude's no-break space after the glyph.
/// </summary>
internal static class C2742OverflowedComposerFixtures
{
    /// <summary>The first paste, collapsed: a readable composer holding the placeholder (plan frame 10).</summary>
    public const string PlaceholderFrame = """
         ▐▛███▛█   Claude Code v2.1.327
        ▝▜██████▀  Opus 5.5 with high effort · Claude API
         ▝▝   ▝▝   /work/worktrees/ws-32-d2


        ──────────────────────────────────────────────────────────────────────────────────────────────────────── task-ffffffff ─
        ❯ [Pasted text #1 +69 lines]
        ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
          ⏵⏵ bypass permissions on (shift+tab to cycle) · install gh for PR status
        """;

    /// <summary>
    /// The final screen after the same body was pasted again: the expanded draft overflows the
    /// screen, so its top rule and prompt row are gone (plan frame 12, Unknown before S1).
    /// </summary>
    public const string FinalFrame = """
          .antiphon/task-ffffffff.md and make your final message a summary that points
          at that path.

          Close with this block immediately above the report token (required for this stage role; a missing block still
          settles as next=unmarked):

          --- next stage ---
          next: <investigate|plan|test-design|code|mutation|review|land|decide|none>
          handoff: <one physical line, at most 400 characters — the sentence the next brief is built from>
          artifact: <optional repo-relative docs/**/*.md path>

          Aliases: design→plan, build|execute→code, verify→review, merge|cleanup→land, testdesign|test design→test-design.
          next: decide means the artifact exists under stated defaults; use blocked + asks: when you cannot produce it without
          an answer.

          End your final message with one line, on its own: `[antiphon-report:ffffffff done]` if the work
          is complete, `[antiphon-report:ffffffff blocked]` if you need a decision or an answer to continue,
          `[antiphon-report:ffffffff failed]` if you could not do it. Nothing after it. Without that line the
          harness cannot tell your report from a status update and will ask you once.

          This task is a **Review** pass. On the line before the report marker, write
          `[antiphon-finding:ffffffff found] <one line: what you found or changed>` if you found a defect,
          resolved a conflict, or changed a file because of what this pass found; write
          `[antiphon-finding:ffffffff clean]` if it ran clean. Running tests or reading code is not a
          finding; a change you had to make is.

          [antiphon-task:ffffffff]
        ────────────────────────────────────────────────────────────────────────────────────────────────────────────────────────
          ⏵⏵ bypass permissions on (shift+tab to cycle) · install gh for PR status
        """;

    /// <summary>The final frame's rows above the bottom rule, and its bottom chrome.</summary>
    public static (string[] Body, string[] Chrome) SplitFinalFrame()
    {
        var rows = FinalFrame.Split('\n');
        var rule = Array.FindLastIndex(rows, r => r.StartsWith('─'));
        return (rows[..rule], rows[rule..]);
    }
}
