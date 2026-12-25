using System.Diagnostics;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The two CARD-0478 land-crash cuts that start and kill a <see cref="PostLandMutationDeliveryWorker"/>
/// child process. They stay on the 1-wide <see cref="ProcessSpawnLimit"/> lane; the rest of the
/// matrix, which only starts git, is in <see cref="PostLandMutationDeliveryTests"/> on the git lane.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class PostLandMutationDeliveryWorkerTests
{
    [Test]
    [Arguments("publication-commit", false)]
    [Arguments("post-submit-process", false)]
    public async Task C478_V09a_LandCrashMatrix(string cut, bool busy) =>
        await PostLandMutationDeliveryTests.LandCrashAsync(cut, busy);

    /// <summary>
    /// CARD-0646: a worker child exits before the shared store opens, so it never starts a container of its own. The malformed
    /// payload fails the worker at once, and its message names the state of the database fixture at that moment.
    /// </summary>
    [Test]
    public async Task A_worker_child_exits_before_the_shared_store_opens()
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { typeof(PostLandMutationDeliveryWorkerTests).Assembly.Location, "--treenode-filter",
                     "/*/*/PostLandMutationDeliveryTests/C478_V09a_LandProducerToCaller" })
            start.ArgumentList.Add(argument);
        start.Environment[PostLandMutationDeliveryWorker.Marker] = "{";
        using var child = Process.Start(start) ?? throw new InvalidOperationException("the worker child did not start");
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await child.WaitForExitAsync(budget.Token); }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
        }
        var text = await stderr + await stdout;
        child.ExitCode.ShouldBe(1, text);
        text.ShouldContain(PostLandMutationDeliveryWorker.Marker + " failed (dbLifecycle=never-requested)");
    }
}
