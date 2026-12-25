using Antiphon.Nightly;

namespace Antiphon.Tests.Scripts;

/// <summary>Runs the status-snapshot command in process on the test's transport, with git read from the given repository.</summary>
internal static class StatusSnapshotRun
{
    internal static (int ExitCode, string Stdout) RunWith(NightlyReportHttp http, string api, string repository, params string[] args)
    {
        var output = new StringWriter();
        var options = StatusSnapshotOptions.Parse(new[] { "--repository", repository, "--runner", "fixture-runner" }.Concat(args).ToArray(), api, "synthetic-task-token", null);
        var exit = StatusSnapshot.Run(options, NightlyHost.Production(output, output), new System.IO.Abstractions.FileSystem(), http, StatusSnapshot.ReadGit, operatorStatus: false);
        return (exit, output.ToString());
    }
}
