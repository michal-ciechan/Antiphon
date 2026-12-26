using System.Diagnostics;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;
using static Antiphon.Tests.Review.ReviewArtifactPrunerTests;

namespace Antiphon.Tests.Review;

/// <summary>
/// GitHub #134: the file store's pruner never follows a symlink or junction. Where the account may not create a directory
/// symlink (Windows without the privilege) the link is a junction made with <c>mklink /J</c>, so this class takes the
/// process lane. Every target lives in this test's own temporary directories.
/// </summary>
[Category("Unit")]
[ParallelLimiter<ProcessSpawnLimit>]
public sealed class ReviewArtifactPrunerLinkTests
{
    private static readonly DateTimeOffset Then = new(2026, 9, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Now = new(2026, 12, 3, 12, 0, 0, TimeSpan.Zero);

    [Test]
    public async Task Linked_run_dated_and_execution_folders_are_never_followed_or_deleted()
    {
        var outside = Directory.CreateTempSubdirectory("review-artifact-outside-");
        var links = new List<string>();
        try
        {
            using var h = new PrunerHarness(Then);
            var real = await h.WriteRunAsync(ReviewRunStatus.Closed, Then.AddDays(1));
            var linkedRun = Guid.NewGuid();
            var linkedMonthRun = Guid.NewGuid();

            // 1. A run directory that is a link to a folder outside the root, holding an artifact-shaped tree.
            var runTarget = Path.Combine(outside.FullName, "run");
            var runTargetFile = Path.Combine(runTarget, "1", Guid.NewGuid().ToString("N"), "1-input.txt.gz");
            Directory.CreateDirectory(Path.GetDirectoryName(runTargetFile)!);
            await File.WriteAllTextAsync(runTargetFile, "outside");
            var runLink = Path.Combine(h.Root, "2026", "09", "02", linkedRun.ToString("N"));
            Directory.CreateDirectory(Path.GetDirectoryName(runLink)!);
            links.Add(await CreateDirectoryLinkAsync(runLink, runTarget));

            // 2. A dated month folder that is a link, with a run tree beneath its target.
            var monthTarget = Path.Combine(outside.FullName, "month");
            var monthTargetFile = Path.Combine(monthTarget, "01", linkedMonthRun.ToString("N"), "1", Guid.NewGuid().ToString("N"),
                "1-input.txt.gz");
            Directory.CreateDirectory(Path.GetDirectoryName(monthTargetFile)!);
            await File.WriteAllTextAsync(monthTargetFile, "outside");
            links.Add(await CreateDirectoryLinkAsync(Path.Combine(h.Root, "2026", "10"), monthTarget));

            // 3. An execution folder inside a real run directory that is a link.
            var executionTarget = Path.Combine(outside.FullName, "execution");
            var executionTargetFile = Path.Combine(executionTarget, "1-output.txt.gz");
            Directory.CreateDirectory(executionTarget);
            await File.WriteAllTextAsync(executionTargetFile, "outside");
            var executionLink = Path.Combine(h.RunDirectory(real), "1", Guid.NewGuid().ToString("N"));
            links.Add(await CreateDirectoryLinkAsync(executionLink, executionTarget));

            h.Clock.SetUtcNow(Now);
            var inventory = await h.Store.InventoryAsync(default);
            inventory.Runs.Select(run => run.RunId).ShouldBe([real], "links are not listed through");
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(h.Root));
            FileReviewArtifactStore.IsPrunableRunDirectory(root, runLink, linkedRun).ShouldBeFalse("a linked run directory");
            FileReviewArtifactStore.IsPrunableRunDirectory(root,
                Path.Combine(h.Root, "2026", "10", "01", linkedMonthRun.ToString("N")), linkedMonthRun).ShouldBeFalse("under a linked dated folder");

            var deleted = await h.Store.DeleteRunsAsync([real, linkedRun, linkedMonthRun], default);
            deleted.Single(run => run.RunId == real).Kept.ShouldBe(1, "the linked execution folder is left");
            deleted.Single(run => run.RunId == linkedRun).Files.ShouldBe(0);
            deleted.Single(run => run.RunId == linkedMonthRun).Files.ShouldBe(0);
            File.Exists(runTargetFile).ShouldBeTrue();
            File.Exists(monthTargetFile).ShouldBeTrue();
            File.Exists(executionTargetFile).ShouldBeTrue();
            Directory.Exists(runLink).ShouldBeTrue("the link itself is not removed either");
            h.RunFiles(real).Where(file => file.EndsWith(".txt.gz", StringComparison.Ordinal)
                && !file.StartsWith(executionLink, StringComparison.Ordinal)).ShouldBeEmpty();

            // Remove the links themselves (never their targets) before the harness deletes its root.
            foreach (var link in links)
                Directory.Delete(link, recursive: false);
            links.Clear();
        }
        finally
        {
            foreach (var link in links)
            {
                try { Directory.Delete(link, recursive: false); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            outside.Delete(recursive: true);
        }
    }

    /// <summary>A directory symlink at <paramref name="link"/>, or a junction where symlinks need a privilege.</summary>
    private static async Task<string> CreateDirectoryLinkAsync(string link, string target)
    {
        try
        {
            Directory.CreateSymbolicLink(link, target);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            var start = new ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var arg in new[] { "/c", "mklink", "/J", Path.GetFullPath(link), Path.GetFullPath(target) })
                start.ArgumentList.Add(arg);
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync();
            var error = child.StandardError.ReadToEndAsync();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await child.WaitForExitAsync(budget.Token);
            child.ExitCode.ShouldBe(0, await error + await output);
        }
        new DirectoryInfo(link).Attributes.HasFlag(FileAttributes.ReparsePoint).ShouldBeTrue(link);
        return link;
    }
}
