using System.Diagnostics;
using Antiphon.Checkpoints;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// One finished run's receipts (state.json, report.json, report.md) and the command lines that read them, for
/// CheckpointReceiptSafetyTests (in process) and CheckpointReceiptProcessContractTests (the tool as a process).
/// </summary>
internal static class CheckpointReceiptCase
{
    public static (string Root, string Run) Create(string root)
    {
        var run = Path.Combine(root, "run");
        Directory.CreateDirectory(run);
        CheckpointFixtures.MarkRun(run, alive: false);
        var observation = new SourceObservation(new string('a', 40), 0, new string('1', 64), DateTimeOffset.UnixEpoch, "known");
        var source = new SourceEvidence { Start = observation, End = observation, State = "clean", BuildSource = "verified" };
        SafeWrite.Require(new RunStateStore().Write(Path.Combine(run, "state.json"), new RunState
        { RunId = "run", Phase = "done", ExitCode = 0, Source = source,
            Builds = [new BuildProgress { Id = "owned", State = "built", Slot = "granted" }],
            Rows = [new RowProgress { Id = "CP-fixture", State = "green", Slot = "granted" }] }));
        ReportWriter.WriteFiles(run, new ReportModel { RunId = "run", Commit = observation.Commit!, Source = source,
            Builds = [new ReportBuild { Id = "owned", Project = "fixture", State = "built", Slot = "granted", Source = source }],
            Rows = [new ReportRow { Id = "CP-fixture", State = "green", Source = source, Executed = 1, Passed = 1, Failed = 0, Skipped = 0,
                Line = "CHECKPOINT CP-fixture commit=" + observation.Commit + " source=" + observation.Commit
                    + " dirty=0 sourceState=clean buildSource=verified executed=1 passed=1 failed=0 skipped=0" }] });
        return (root, run);
    }

    public static string[] Args(string root, string run, string verb) =>
        verb == "validate" ? ["validate", "--evidence", Path.Combine(run, "report.json"), "--expected-source-sha", new string('a', 40), "--repo-root", root]
        : (verb.StartsWith("report", StringComparison.Ordinal)
            ? new[] { "report" }.Concat(verb.Contains("json", StringComparison.Ordinal) ? new[] { "--json" } : [])
                .Concat(verb.Contains("merge", StringComparison.Ordinal) ? new[] { "--merge" } : [])
            : new[] { verb }).Concat(new[] { "--repo-root", root, "--run", run, "--results-root", root }).ToArray();

    /// <summary>The tool as a child process, under a hard bound of four seconds on its exit and output.</summary>
    public static Task<(int Exit, string Output)> Child(string root, string run, string verb)
    {
        var start = new ProcessStartInfo("dotnet");
        var testAssembly = typeof(CheckpointReceiptCase).Assembly.Location;
        foreach (var arg in new[] { "exec", "--runtimeconfig", Path.ChangeExtension(testAssembly, ".runtimeconfig.json"),
            "--depsfile", Path.ChangeExtension(testAssembly, ".deps.json"), typeof(Antiphon.Checkpoints.Program).Assembly.Location }.Concat(Args(root, run, verb)))
            start.ArgumentList.Add(arg);
        return Child(start);
    }

    private static async Task<(int Exit, string Output)> Child(ProcessStartInfo start)
    {
        var launch = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            var result = await CheckpointFixtureProcess.RunAsync(start, deadline.Token);
            return (result.Exit, result.Stdout + result.Stderr);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            return (-1, FormattableString.Invariant($"HUNG: four-second hard bound on exit and output drains (wall={launch.Elapsed.TotalSeconds:F3}s)"));
        }
    }
}
