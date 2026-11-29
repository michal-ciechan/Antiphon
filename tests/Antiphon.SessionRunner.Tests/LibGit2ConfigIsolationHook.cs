using Antiphon.Tests.TestHelpers;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// As in Antiphon.Tests (<c>LibGit2ConfigIsolationAssemblyHook</c>): libgit2 in this process reads no system, global
/// or XDG file, and this process's git children read no system file. Without it libgit2 sees Git for Windows' system
/// core.autocrlf while the isolated children do not, so <c>GitStatusConfigAgreement</c> sends every runner status
/// to git. A run that sets GIT_CONFIG_NOSYSTEM itself keeps its value.
/// </summary>
internal static class LibGit2ConfigIsolationHook
{
    [Before(Assembly)]
    public static void IsolateLibGit2Config()
    {
        LibGit2ConfigIsolation.IsolateLibGit2Config();
        if (Environment.GetEnvironmentVariable("GIT_CONFIG_NOSYSTEM") is null)
            Environment.SetEnvironmentVariable("GIT_CONFIG_NOSYSTEM", "1");
    }
}
