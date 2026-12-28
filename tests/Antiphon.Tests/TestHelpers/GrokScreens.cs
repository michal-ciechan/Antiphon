using System.Text.Json;
using Antiphon.Tests.Infrastructure;

namespace Antiphon.Tests.TestHelpers;

/// <summary>Grok 1.0.41 screens. Linux draws U+276F in the composer, Windows an ASCII '&gt;'.</summary>
internal static class GrokScreens
{
    public const string IdleHint = "Shift+Tab:mode  \u2502  Ctrl+x:shortcuts";
    public const string CancelHint = "Ctrl+c:cancel";
    public const string QueueHint = "Ctrl+c:cancel  \u2502  Ctrl+;:queue";

    /// <summary>Recorded on server2 (idle).</summary>
    public static string LinuxEmpty()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Fixture("card1004", "linux-startup-frames.json")));
        return json.RootElement.GetProperty("captures")[0].GetProperty("screen").GetString()!;
    }

    public static string LinuxDraftOfTwoLines()
    {
        var lines = LinuxEmpty().Replace(IdleHint, QueueHint).Split('\n').ToList();
        var row = lines.FindIndex(l => l.Contains('\u276f'));
        lines.Insert(row + 1, lines[row].Replace('\u276f', ' ').Replace("\u2502          ", "\u2502   second "));
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Transcribed, not recorded: the lower part was typed off a Grok 1.0.41 (4220f3b224a6) on server2 whose shell command
    /// had run for an hour, and rebuilt to 120x30 with neutral names. The rows above the status line are filled in.
    /// The box is drawn, and the last line is the one of an idle Grok: it does not offer Ctrl+c:cancel.
    /// </summary>
    public static string LinuxShellCommand(string variant = "")
    {
        var screen = File.ReadAllText(Path.Combine(DockerStackDocuments.RepoRoot, "tests", "Antiphon.Tests", "Fixtures",
            "grok-1.0.41-linux-shell-command.transcribed.txt")).ReplaceLineEndings("\n");
        return variant switch
        {
            "" => screen,
            "without-tasks" => string.Join('\n', screen.Split('\n').Select((line, row) => row is 20 or 21 ? "" : line)),
            "draft" => screen.Replace("\u276f         ", "\u276f GK-DRAFT"),
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "unmapped variant"),
        };
    }

    /// <summary>Recorded on Windows while the model answers.</summary>
    public static string Working()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Fixture("card0778", "startup-frames.json")));
        return Find(json.RootElement) ?? throw new InvalidOperationException("no recorded frame of a working Grok");

        static string? Find(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().Select(p => Find(p.Value)).FirstOrDefault(s => s is not null),
            JsonValueKind.Array => e.EnumerateArray().Select(Find).FirstOrDefault(s => s is not null),
            JsonValueKind.String when e.GetString() is { } s && s.Contains(CancelHint) && s.Contains('\n') => s,
            _ => null,
        };
    }

    /// <summary>The composer is not drawn, or is drawn in a way that nobody knows.</summary>
    public static string WithoutComposer(string hint) =>
        "  output of a long command\n  more output\n\n  " + hint + "\n";

    private static string Fixture(string folder, string file) => Path.Combine(
        DockerStackDocuments.RepoRoot, "tests", "Antiphon.Tests", "Agents", "Fixtures", folder, file);
}
