namespace Antiphon.Agents.Pty.Tests;

/// <summary>
/// CARD-2402: Claude 2.1.341's Bypass Permissions warning as rendered text. The runner snapshot of
/// session 06b2896b (investigation §3) marked the selection with ASCII <c>&gt;</c>; the M-1
/// throwaway on the modern ConPTY rendered <c>❯</c>. Both are real, so <see cref="Screen"/> takes
/// the marker. The default is the measured <c>❯</c>.
/// </summary>
internal static class BypassPermissionsFixture
{
    public const string Title = "WARNING: Claude Code running in Bypass Permissions mode";
    public const string ChangedTitle = "WARNING: Claude Code running in restricted mode";

    public static string Screen(bool onYes = false, char marker = '❯', string title = Title)
    {
        var noRow = onYes ? "    No, exit" : $"  {marker} No, exit";
        var yesRow = onYes ? $"  {marker} Yes, I accept" : "    Yes, I accept";
        return new string('─', 120) + "\n"
            + $"  {title}\n"
            + "\n"
            + "  In Bypass Permissions mode, Claude Code will not ask for your approval before running potentially dangerous\n"
            + "  commands.\n"
            + "  This mode should only be used in a sandboxed container/VM that has restricted internet access and can easily be\n"
            + "  restored if damaged.\n"
            + "\n"
            + "  By proceeding, you accept all responsibility for actions taken while running in Bypass Permissions mode.\n"
            + "\n"
            + "  https://code.claude.com/docs/en/security\n"
            + "\n"
            + noRow + "\n"
            + yesRow + "\n"
            + "\n"
            + "  enter to confirm · esc to cancel";
    }

    /// <summary>The real title and footer around a numbered menu: never the bypass kind.</summary>
    public static string NumberedScreen(char marker = '❯') =>
        Screen(marker: marker)
            .Replace($"  {marker} No, exit\n    Yes, I accept", $"  {marker} 1. Yes, I accept\n    2. No, exit");

    public const string Composer =
        "────────────────────────────────────────\n> \n────────────────────────────────────────\n? for shortcuts";
}
