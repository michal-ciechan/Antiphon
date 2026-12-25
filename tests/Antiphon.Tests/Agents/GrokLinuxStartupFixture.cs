using System.Text.Json;

namespace Antiphon.Tests.Agents;

/// <summary>The captured Linux Grok start screens (card1004).</summary>
internal static class GrokLinuxStartupFixture
{
    public static JsonDocument Read() => JsonDocument.Parse(File.ReadAllText(Path.Combine(
        AppContext.BaseDirectory, "Agents", "Fixtures", "card1004", "linux-startup-frames.json")));

    public static string Screen(string version)
    {
        using var document = Read();
        return document.RootElement.GetProperty("captures").EnumerateArray()
            .Single(x => x.GetProperty("cliVersion").GetString() == version)
            .GetProperty("screen").GetString()!;
    }
}
