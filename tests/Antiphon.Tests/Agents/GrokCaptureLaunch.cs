using Antiphon.FakeLlmApi;

namespace Antiphon.Tests.Agents;

/// <summary>Working folder and environment of a Grok size capture, in place or in a disposable home.</summary>
internal static class GrokCaptureLaunch
{
    internal static (string Cwd, Dictionary<string, string> Env) For(string root, bool disposable)
    {
        var env = new Dictionary<string, string> { ["ANTIPHON_PTY_AUDIT"] = "0" };
        if (!disposable) return (root, env);
        var home = Path.Combine(root, "home");
        return (DisposableGrok.CreateWorkspace(home), DisposableGrok.EnvironmentFor(home, env));
    }
}
