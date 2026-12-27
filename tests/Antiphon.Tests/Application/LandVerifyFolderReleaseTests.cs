using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// CARD-0669. A verification with no supplied output creates one
/// <c>antiphon-land-verify-&lt;guid&gt;</c> folder under the temp root. Success removes that
/// folder. Failure and cancellation leave it, including the TRX, for the runner temp sweep.
/// A supplied path, another landing's folder, and a link are left alone.
/// </summary>
[Category("Unit")]
public sealed class LandVerifyFolderReleaseTests
{
    [Test]
    public async Task C0669_SuccessRemovesTheDisposableFolder()
    {
        string? folder = null;
        try
        {
            var result = await VerifyAsync(filter: null, run: args =>
            {
                folder = Artifacts(args);
                File.WriteAllText(Path.Combine(folder, "built.txt"), "ok");
                return Ok();
            });

            result.Ok.ShouldBeTrue(result.Tail);
            IsDisposableVerifyFolder(folder!).ShouldBeTrue();
            Directory.Exists(folder).ShouldBeFalse();
        }
        finally { DeleteIfPresent(folder); }
    }

    [Test]
    public async Task C0669_FailureKeepsTheReportInTheDisposableFolder()
    {
        string? folder = null;
        var sibling = CreateSibling();
        try
        {
            var result = await VerifyAsync(filter: "/*/*/SomeTests/*", run: args =>
            {
                if (args[0] == "build")
                {
                    folder = Artifacts(args);
                    File.WriteAllText(Path.Combine(folder, "build.log"), "error CS0001: boom");
                    return Ok();
                }
                var results = args[Array.IndexOf(args, "--results-directory") + 1];
                File.WriteAllText(Path.Combine(results, "landing-verification.trx"),
                    """<TestRun><ResultSummary><Counters total="1" executed="1" passed="0" failed="1" /></ResultSummary></TestRun>""");
                return new AgentTaskLandService.ProcessResult(false, "", "C0669-KEEP-THIS-FAILURE") { ExitCode = 1 };
            });

            result.Ok.ShouldBeFalse();
            result.Step.ShouldBe("tests");
            result.KeptOutput.ShouldContain("C0669-KEEP-THIS-FAILURE");
            Directory.Exists(folder).ShouldBeTrue();
            File.ReadAllText(Path.Combine(folder!, "build.log")).ShouldBe("error CS0001: boom");
            Directory.EnumerateFiles(folder!, "landing-verification.trx", SearchOption.AllDirectories)
                .ShouldHaveSingleItem();
            File.ReadAllText(Path.Combine(sibling, "other.txt")).ShouldBe("keep");
        }
        finally
        {
            DeleteIfPresent(folder);
            DeleteIfPresent(sibling);
        }
    }

    [Test]
    public async Task C0669_CancellationLeavesTheFolder()
    {
        string? folder = null;
        using var canceled = new CancellationTokenSource();
        try
        {
            await Should.ThrowAsync<OperationCanceledException>(() => VerifyAsync(filter: null, canceled.Token, args =>
            {
                folder = Artifacts(args);
                File.WriteAllText(Path.Combine(folder, "partial.log"), "still running");
                canceled.Cancel();
                canceled.Token.ThrowIfCancellationRequested();
                return Ok();
            }));

            Directory.Exists(folder).ShouldBeTrue();
            File.ReadAllText(Path.Combine(folder!, "partial.log")).ShouldBe("still running");
        }
        finally { DeleteIfPresent(folder); }
    }

    [Test]
    [Timeout(15_000)]
    public async Task C0669_TwoVerificationsRemoveOnlyTheirOwnFolders()
    {
        var paths = new List<string>();
        var sibling = CreateSibling();
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            Task<LandVerification> Start() => VerifyAsync(filter: null, run: async args =>
            {
                var folder = Artifacts(args);
                lock (paths)
                {
                    paths.Add(folder);
                    if (paths.Count == 2) bothStarted.TrySetResult();
                }
                File.WriteAllText(Path.Combine(folder, "built.txt"), "ok");
                await release.Task;
                return Ok();
            });

            var first = Start();
            var second = Start();
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            paths.Count.ShouldBe(2);
            paths.Distinct(StringComparer.Ordinal).Count().ShouldBe(2);
            release.TrySetResult();
            var results = await Task.WhenAll(first, second);

            results.ShouldAllBe(result => result.Ok);
            foreach (var folder in paths)
                Directory.Exists(folder).ShouldBeFalse();
            File.ReadAllText(Path.Combine(sibling, "other.txt")).ShouldBe("keep");
        }
        finally
        {
            release.TrySetResult();
            foreach (var folder in paths) DeleteIfPresent(folder);
            DeleteIfPresent(sibling);
        }
    }

    [Test]
    public async Task C0669_AnInnerLinkIsNotFollowed()
    {
        string? folder = null;
        var sentinel = Directory.CreateTempSubdirectory("card-0669-target-");
        File.WriteAllText(Path.Combine(sentinel.FullName, "keep.txt"), "keep");
        try
        {
            var result = await VerifyAsync(filter: null, run: args =>
            {
                folder = Artifacts(args);
                Directory.CreateSymbolicLink(Path.Combine(folder, "jump"), sentinel.FullName);
                return Ok();
            });

            result.Ok.ShouldBeTrue(result.Tail);
            Directory.Exists(folder).ShouldBeFalse();
            File.ReadAllText(Path.Combine(sentinel.FullName, "keep.txt")).ShouldBe("keep");
        }
        finally
        {
            DeleteIfPresent(folder);
            sentinel.Delete(recursive: true);
        }
    }

    [Test]
    public async Task C0669_AReplacedFolderIsNotFollowed()
    {
        string? folder = null;
        var sentinel = Directory.CreateTempSubdirectory("card-0669-replaced-");
        File.WriteAllText(Path.Combine(sentinel.FullName, "keep.txt"), "keep");
        try
        {
            var result = await VerifyAsync(filter: null, run: args =>
            {
                folder = Artifacts(args);
                Directory.Delete(folder);
                Directory.CreateSymbolicLink(folder, sentinel.FullName);
                return Ok();
            });

            result.Ok.ShouldBeTrue(result.Tail);
            File.ReadAllText(Path.Combine(sentinel.FullName, "keep.txt")).ShouldBe("keep");
            ((File.GetAttributes(folder!) & FileAttributes.ReparsePoint) != 0).ShouldBeTrue();
        }
        finally
        {
            UnlinkIfPresent(folder);
            sentinel.Delete(recursive: true);
        }
    }

    [Test]
    public async Task C0669_ASuppliedOutputStays()
    {
        var supplied = Path.Combine(Path.GetTempPath(), "antiphon-land-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(supplied);
        try
        {
            var result = await VerifyAsync(filter: null, artifactsPath: supplied, run: args =>
            {
                Artifacts(args).ShouldBe(supplied);
                File.WriteAllText(Path.Combine(supplied, "built.txt"), "ok");
                return Ok();
            });

            result.Ok.ShouldBeTrue(result.Tail);
            File.ReadAllText(Path.Combine(supplied, "built.txt")).ShouldBe("ok");
        }
        finally { DeleteIfPresent(supplied); }
    }

    [Test]
    public async Task C0669_ALockedFileOnWindowsDoesNotFailTheVerification()
    {
        if (!OperatingSystem.IsWindows())
            throw new TUnit.Core.Exceptions.SkipTestException(
                "A sharing violation that keeps the folder is a Windows file lock. Linux unlinks an open file.");

        string? folder = null;
        FileStream? locked = null;
        try
        {
            var result = await VerifyAsync(filter: null, run: args =>
            {
                folder = Artifacts(args);
                locked = new FileStream(Path.Combine(folder, "live.bin"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                locked.WriteByte(7);
                locked.Flush();
                return Ok();
            });

            result.Ok.ShouldBeTrue(result.Tail);
            Directory.Exists(folder).ShouldBeTrue();
            locked!.Position = 0;
            locked.ReadByte().ShouldBe(7);
        }
        finally
        {
            locked?.Dispose();
            DeleteIfPresent(folder);
        }
    }

    private static Task<LandVerification> VerifyAsync(string? filter,
        Func<string[], AgentTaskLandService.ProcessResult> run, string? artifactsPath = null) =>
        VerifyAsync(filter, CancellationToken.None, args => Task.FromResult(run(args)), artifactsPath);

    private static Task<LandVerification> VerifyAsync(string? filter, CancellationToken ct,
        Func<string[], AgentTaskLandService.ProcessResult> run) =>
        VerifyAsync(filter, ct, args => Task.FromResult(run(args)));

    private static Task<LandVerification> VerifyAsync(string? filter,
        Func<string[], Task<AgentTaskLandService.ProcessResult>> run) =>
        VerifyAsync(filter, CancellationToken.None, run);

    private static Task<LandVerification> VerifyAsync(string? filter, CancellationToken ct,
        Func<string[], Task<AgentTaskLandService.ProcessResult>> run, string? artifactsPath = null)
    {
        var worktree = Path.Combine(Path.GetTempPath(), "card-0669-absent-" + Guid.NewGuid().ToString("N"));
        return AgentTaskLandService.VerifyWithObserverAsync(worktree, filter, observer: null, ct,
            runProcess: (_, _, _, _, args) => run(args), artifactsPath: artifactsPath);
    }

    private static AgentTaskLandService.ProcessResult Ok() =>
        new(true, "", "") { ExitCode = 0 };

    private static string Artifacts(string[] args)
    {
        var index = Array.IndexOf(args, "--artifacts-path");
        index.ShouldBeGreaterThanOrEqualTo(0);
        return args[index + 1];
    }

    private static bool IsDisposableVerifyFolder(string path)
    {
        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
        var parent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(path)!);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return name.Length == "antiphon-land-verify-".Length + 32
            && name.StartsWith("antiphon-land-verify-", StringComparison.Ordinal)
            && string.Equals(parent, temp, comparison);
    }

    private static string CreateSibling()
    {
        var sibling = Path.Combine(Path.GetTempPath(), "antiphon-land-verify-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sibling);
        File.WriteAllText(Path.Combine(sibling, "other.txt"), "keep");
        return sibling;
    }

    private static void DeleteIfPresent(string? path)
    {
        if (path is null || !Directory.Exists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path, recursive: false);
            return;
        }
        Directory.Delete(path, recursive: true);
    }

    private static void UnlinkIfPresent(string? path)
    {
        if (path is null || !Path.Exists(path)) return;
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            Directory.Delete(path, recursive: false);
        else
            DeleteIfPresent(path);
    }
}
