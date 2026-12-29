using Antiphon.FakeLlmApi;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Agents.Pty.Tests;

[Category("Unit")]
public sealed class DisposableGrokTests
{
    [Test]
    public void C857_Disposable_canary_preserves_the_proxy_and_native_session_path()
    {
        var home = Directory.CreateTempSubdirectory("grok-canary-").FullName;
        try
        {
            var id = Guid.NewGuid();
            var stub = GrokNativeSessionCanaryTests.ProxyEnvironment("http://127.0.0.1:9");
            var cwd = DisposableGrok.CreateWorkspace(home);
            var env = DisposableGrok.EnvironmentFor(home, stub);
            env["GROK_CLI_CHAT_PROXY_BASE_URL"].ShouldBe("http://127.0.0.1:9");
            env["GROK_XAI_API_BASE_URL"].ShouldBe("http://127.0.0.1:9");
            env.ShouldNotContainKey("GROK_AUTH_PATH");
            stub.ShouldNotContainKey("GROK_HOME");
            var args = GkSession.LaunchArgs(id.ToString("D"));
            args.ShouldNotContain("--cwd");
            var session = GkSession.SessionDirectory(env["GROK_HOME"], cwd, id.ToString("D"));
            Directory.CreateDirectory(session);
            GrokNativeSessionStore.TryLocateSessionDirectory(home, id).ShouldBe(session);
        }
        finally { Directory.Delete(home, recursive: true); }
    }
}
