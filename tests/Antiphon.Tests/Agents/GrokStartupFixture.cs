using System.Text.Json;

namespace Antiphon.Tests.Agents;

internal static class GrokStartupFixture
{
    private static readonly string PathName = Path.Combine(AppContext.BaseDirectory,
        "Agents", "Fixtures", "card0778", "startup-frames.json");

    public static JsonDocument Read() => JsonDocument.Parse(File.ReadAllText(PathName));

    public static JsonElement Capture(JsonDocument document, string prefix) => document.RootElement
        .GetProperty("captures").EnumerateObject().Single(x => x.Name.StartsWith(prefix, StringComparison.Ordinal)).Value;

    public static string Screen(JsonElement capture, int afterChunk) => capture.GetProperty("checkpoints")
        .EnumerateArray().Single(x => x.GetProperty("afterChunk").GetInt32() == afterChunk)
        .GetProperty("screen").GetString()!;

    public static string ReadyScreen()
    {
        using var document = Read();
        return Screen(Capture(document, "idle-"), 40);
    }
}
