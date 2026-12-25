using System.Text;

namespace Antiphon.FakeCodex;

/// <summary>
/// Full-frame repaints in the measured Codex layouts (fixtures v0156-trust-prompt, v0160-idle/running/done and the
/// v0177-* ruled composer in
/// Antiphon.Agents.Pty.Tests/Fixtures/CodexStartup): what CodexStartupScreen, CodexTrustPromptDetector,
/// CodexWorkingIndicator and CodexPointerComposerEvidence read. Every repaint clears and redraws the whole screen.
/// </summary>
internal static class Screen
{
    private static readonly object Gate = new();
    private static readonly Stream Stdout = Console.OpenStandardOutput();

    public static int Width
    {
        get
        {
            try { return Console.WindowWidth > 20 ? Console.WindowWidth : 120; }
            catch { return 120; }
        }
    }

    public static int Height
    {
        get
        {
            try { return Console.WindowHeight > 10 ? Console.WindowHeight : 30; }
            catch { return 30; }
        }
    }

    public static void Write(string text)
    {
        lock (Gate)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            Stdout.Write(bytes, 0, bytes.Length);
            Stdout.Flush();
        }
    }

    public static void Paint(IReadOnlyList<string> lines)
    {
        var height = Height;
        var shown = lines.Count > height ? lines.Skip(lines.Count - height).ToList() : lines.ToList();
        Write("\x1b[?25l\x1b[H\x1b[2J" + string.Join("\r\n", shown) + "\x1b[?25h");
    }

    public static List<string> TrustFrame(string cwd) =>
    [
        "",
        $"  >_ OpenAI Codex (v{Program.Version})",
        "",
        $"  Folder access {cwd}",
        "",
        "  Trust this folder? Codex can read, edit, and run files here, subject to your permission settings.",
        "  Your trust decision will be saved.",
        "",
        "› 1. Trust and continue",
        "  2. Quit",
        "",
        "  enter continue · esc quit",
    ];

    public static List<string> SessionFrame(
        string cwd, string model, string effort, IReadOnlyList<string> history, string? working, Composer composer)
    {
        var lines = new List<string>
        {
            "",
            $"  >_ OpenAI Codex (v{Program.Version})",
            $"     {cwd}",
            "  permissions: YOLO mode",
            "",
        };
        lines.AddRange(history);
        if (working is not null)
        {
            lines.Add(working);
            lines.Add("");
        }
        // codex-cli 0.177 (fixtures v0177-*): the composer sits between two full-width rules, the lower one directly
        // over the model footer.
        lines.Add(Rule());
        lines.AddRange(ComposerRows(composer));
        lines.Add(Rule());
        lines.Add($"  {DisplayModel(model)} {effort} · {cwd}");
        return lines;
    }

    /// <summary>A full-width row of U+2500, the 0.177 composer rule (CodexStartupScreen.IsComposerRuleRow).</summary>
    private static string Rule() => new('─', Width);

    /// <summary>The composer: the idle hint, a held burst as a chip, or the text wrapped (last ten rows).</summary>
    private static IEnumerable<string> ComposerRows(Composer composer)
    {
        if (composer.FlushPending)
            return [$"› [Pasted Content {composer.Text.Length} chars]"];
        var text = composer.Text;
        if (text.Length == 0)
            return ["› Ask Codex to do anything"];

        var width = Math.Max(20, Width - 4);
        var rows = new List<string>();
        foreach (var logical in text.Split('\n'))
        {
            if (logical.Length == 0)
            {
                rows.Add("");
                continue;
            }
            for (var i = 0; i < logical.Length; i += width)
                rows.Add(logical.Substring(i, Math.Min(width, logical.Length - i)));
        }
        var tail = rows.Count > 10 ? rows.Skip(rows.Count - 10).ToList() : rows;
        var result = new List<string>(tail.Count);
        for (var i = 0; i < tail.Count; i++)
            result.Add((i == 0 ? "› " : "  ") + tail[i]);
        return result;
    }

    /// <summary><c>gpt-6.2-sol</c> renders as <c>GPT-6.2-Sol</c>, the footer form CodexStartupScreen reads.</summary>
    internal static string DisplayModel(string model)
    {
        var parts = model.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !parts[0].Equals("gpt", StringComparison.OrdinalIgnoreCase))
            return "GPT-" + model;
        var sb = new StringBuilder("GPT");
        foreach (var part in parts.Skip(1))
            sb.Append('-').Append(char.ToUpperInvariant(part[0])).Append(part[1..]);
        return sb.ToString();
    }
}

/// <summary>The trust decision, kept where real Codex keeps it: <c>[projects.'&lt;cwd&gt;']</c> in config.toml.</summary>
internal static class TrustStore
{
    private static string ConfigPath(string codexHome) => Path.Combine(codexHome, "config.toml");

    private static string Header(string cwd) => $"[projects.'{cwd}']";

    public static bool IsTrusted(string codexHome, string cwd)
    {
        var path = ConfigPath(codexHome);
        if (!File.Exists(path))
            return false;
        var lines = File.ReadAllLines(path);
        for (var i = 0; i < lines.Length - 1; i++)
        {
            if (string.Equals(lines[i].Trim(), Header(cwd), StringComparison.OrdinalIgnoreCase)
                && lines[i + 1].Replace(" ", "", StringComparison.Ordinal) == "trust_level=\"trusted\"")
                return true;
        }
        return false;
    }

    public static void Trust(string codexHome, string cwd) =>
        File.AppendAllText(ConfigPath(codexHome), $"{Environment.NewLine}{Header(cwd)}{Environment.NewLine}trust_level = \"trusted\"{Environment.NewLine}");
}
