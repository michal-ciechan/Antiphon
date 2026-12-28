using System.Security.Cryptography;
using System.Text;
using Antiphon.Agents.Pty;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

/// <summary>
/// Grok 1.0.92 on the desktop paints the composer with square box corners. The 1.0.41
/// dashboards (rounded corners) stay covered by GrokStartupReadinessTests and
/// GrokLinuxStartupReadinessTests.
/// </summary>
[Category("Unit")]
public class GrokStartupReadiness1092Tests
{
    private static string Screen() => File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
        "Agents", "Fixtures", "grok-1.0.92", "windows-dashboard-120x30.txt")).Replace("\r\n", "\n");

    // As reported: footer hint directly under the box.
    private static string Reported() => Screen();

    // The 1.0.41 spacing: one blank row between the box and the hint.
    private static string Spaced()
    {
        var rows = Screen().Split('\n').ToList();
        var hint = rows.FindIndex(x => x.Contains("Shift+Tab:mode", StringComparison.Ordinal));
        rows.Insert(hint, "");
        rows.RemoveAt(rows.Count - 1);
        return string.Join('\n', rows);
    }

    // The hint separator rendered as ASCII.
    private static string AsciiHint() => Screen().Replace("Shift+Tab:mode  │  Ctrl+x", "Shift+Tab:mode  |  Ctrl+x");

    private static string Variant(string name) => name switch
    {
        "reported" => Reported(),
        "spaced" => Spaced(),
        "ascii-hint" => AsciiHint(),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Test]
    public void Fixture_is_the_reported_square_corner_dashboard()
    {
        var screen = Screen();
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(screen)))
            .ShouldBe("3cfbbefada35a98d7d721f16556361a17e5ab64dbadbe7f0970b877b5a8b0ed2");
        var rows = screen.Split('\n');
        rows.Length.ShouldBe(30);
        rows[1].ShouldEndWith("1.8k / 256k │ [Dashboard]");
        rows[24][2].ShouldBe('┌');
        rows[24][117].ShouldBe('┐');
        rows[25].Substring(2, 3).ShouldBe("│ >");
        rows[26][2].ShouldBe('└');
        rows[26].ShouldEndWith(" Grok 4.7 (high) · always-approve ─┘");
        rows[27].ShouldBe(GrokStartupScreen.EnabledHint);
    }

    [Test]
    [Arguments("reported")]
    [Arguments("spaced")]
    [Arguments("ascii-hint")]
    public void Square_corner_dashboard_is_ready(string variant)
    {
        var observation = GrokStartupScreen.Classify(Variant(variant));
        observation.Reason.ShouldBe(GrokStartupReason.Ready);
        observation.IsReady.ShouldBeTrue();
        var tracker = new GrokReadyTracker(TimeSpan.FromSeconds(1));
        tracker.Observe(observation, TimeSpan.Zero).ShouldBeFalse();
        tracker.Observe(GrokStartupScreen.Classify(Variant(variant)), TimeSpan.FromSeconds(1)).ShouldBeTrue();
    }

    [Test]
    public void Square_corner_composer_is_ready_when_resumed()
    {
        var observation = GrokStartupScreen.ClassifyResumed(Reported());
        observation.Reason.ShouldBe(GrokStartupReason.Ready);
        observation.IsReady.ShouldBeTrue();
    }

    [Test]
    public void Square_corner_screen_with_a_status_row_or_draft_is_not_ready()
    {
        var rows = Reported().Split('\n');
        var status = (string[])rows.Clone();
        status[22] = "     Starting session";
        GrokStartupScreen.Classify(string.Join('\n', status)).Reason.ShouldBe(GrokStartupReason.StartingSession);
        var draft = (string[])rows.Clone();
        draft[25] = "  │ > hello" + new string(' ', 106) + "│";
        draft[25].Length.ShouldBe(118);
        GrokStartupScreen.Classify(string.Join('\n', draft)).Reason.ShouldBe(GrokStartupReason.ComposerUnavailable);
        var working = (string[])rows.Clone();
        working[27] = "  Ctrl+c:cancel  │  Ctrl+;:queue";
        GrokStartupScreen.Classify(string.Join('\n', working)).IsReady.ShouldBeFalse();
    }
}
