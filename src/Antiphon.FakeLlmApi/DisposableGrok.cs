namespace Antiphon.FakeLlmApi;

/// <summary>Only for test-owned Grok homes. Ordinary agent launches retain their own project and MCPs.</summary>
public static class DisposableGrok
{
    public static string CreateWorkspace(string home)
    {
        // Grok 1.0.41 merges .grok/config.toml from every ancestor up to the Git root.
        var cwd = Path.Combine(home, "work");
        Directory.CreateDirectory(cwd);
        LibGit2Sharp.Repository.Init(cwd);
        return cwd;
    }

    // Tests exercising a repository use their own fresh Git fixture as the discovery boundary.
    public static Dictionary<string, string> EnvironmentFor(string home,
        IReadOnlyDictionary<string, string>? overlay = null)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (overlay is not null)
            foreach (var pair in overlay) env[pair.Key] = pair.Value;
        env["GROK_HOME"] = env["HOME"] = env["USERPROFILE"] = home;
        env["GROK_CONFIG_PATH"] = Path.Combine(home, "config.toml");
        env["GROK_CLAUDE_MCPS_ENABLED"] = "false";
        env["GROK_CURSOR_MCPS_ENABLED"] = "false";
        env["GROK_CODEX_MCPS_ENABLED"] = "false";
        env["GROK_DISABLE_AUTOUPDATER"] = "1";
        return env;
    }
}
