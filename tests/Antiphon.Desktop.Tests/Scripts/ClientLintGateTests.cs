using System.IO.Abstractions;
using Antiphon.Nightly;
using Antiphon.Tests.Scripts.Nightly;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Scripts;

/// <summary>
/// CARD-0612. The affected check for a client-file landing: the whole-client lint gate
/// (eslint . --max-warnings 0, content cache), the same one lint-client runs. It fails when eslint does.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(900_000)]
public sealed class ClientLintGateTests
{
    [Test]
    public void Whole_client_lint_exits_clean(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var root = Root();
        using var output = new StringWriter();
        var host = new NightlyHost
        {
            Clock = TimeProvider.System,
            Git = new FakeGit().Run,
            Launcher = new RecordingLauncher(),
            Processes = new FakeProcessTable(),
            Probe = new FakeHostProbe { PlatformName = OperatingSystem.IsWindows() ? "windows" : "linux" },
            Out = output,
            Error = output,
            Trace = TextWriter.Null,
        };
        var code = ClientLint.Run(new ClientLintOptions { RepoRoot = root }, host, new FileSystem(), ClientTools.RunProcess);
        code.ShouldBe(0, output.ToString());
    }

    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Antiphon.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("Antiphon.sln was not found.");
    }
}
