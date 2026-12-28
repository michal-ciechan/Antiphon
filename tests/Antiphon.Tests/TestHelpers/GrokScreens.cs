using System.Text.Json;
using Antiphon.Tests.Infrastructure;

namespace Antiphon.Tests.TestHelpers;

/// <summary>Grok 1.0.41 screens. Linux draws U+276F in the composer, Windows an ASCII '&gt;'.</summary>
internal static class GrokScreens
{
    /// <summary>Recorded on server2 (idle).</summary>
    public static string LinuxEmpty()
    {
        using var json = JsonDocument.Parse(File.ReadAllText(Fixture("card1004", "linux-startup-frames.json")));
        return json.RootElement.GetProperty("captures")[0].GetProperty("screen").GetString()!;
    }

    public static string LinuxDraftOfTwoLines()
    {
        var lines = LinuxShellCommand().Split('\n').ToList();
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
        var rows = screen.Split('\n');
        return variant switch
        {
            "" => screen,
            "ended" => string.Join('\n', rows.Select((line, row) => row is 18 or 20 or 21 ? "" : line)),
            // Then the row stands directly above the box, as in every recorded frame.
            "without-tasks" => string.Join('\n', rows.Select((line, row) => row switch { 21 => rows[18], 18 or 20 => "", _ => line })),
            "draft" => screen.Replace("\u276f         ", "\u276f GK-DRAFT"),
            _ => throw new ArgumentOutOfRangeException(nameof(variant), variant, "unmapped variant"),
        };
    }

    /// <summary>Recorded on Windows while the model answers.</summary>
    public static string Working() => Recorded().First(screen => screen.Contains("[stop]"));

    /// <summary>Every recorded screen of a started or starting Grok, on both systems.</summary>
    public static IReadOnlyList<string> Recorded()
    {
        return [.. new[] { Fixture("card0778", "startup-frames.json"), Fixture("card0861", "startup-sizes.json"),
                Fixture("card1004", "linux-startup-frames.json"), Fixture("card1006", "synthetic-blocking-frames.json") }
            .SelectMany(file => Screens(JsonDocument.Parse(File.ReadAllText(file)).RootElement))];

        static IEnumerable<string> Screens(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.Object => e.EnumerateObject().SelectMany(p => Screens(p.Value)),
            JsonValueKind.Array => e.EnumerateArray().SelectMany(Screens),
            JsonValueKind.String when e.GetString() is { } s && s.Count(c => c == '\n') > 8 => [s],
            _ => [],
        };
    }

    private static string Fixture(string folder, string file) => Path.Combine(
        DockerStackDocuments.RepoRoot, "tests", "Antiphon.Tests", "Agents", "Fixtures", folder, file);
}
