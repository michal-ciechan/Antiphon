using System.Diagnostics;
using System.Text.Json;
using Antiphon.Checkpoints;
using Shouldly;
using TUnit.Core;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class CheckpointTempScopeTests : CheckpointTestBase
{
    [Test]
    public async Task teardown_clears_read_only_git_objects_before_windows_delete()
    {
        string? gitObject = null;
        var scope = new CheckpointTestScope(beforeDelete: _ =>
        {
            // Force the Windows deletion rule on Linux as well.
            if ((File.GetAttributes(gitObject!) & FileAttributes.ReadOnly) != 0)
                throw new UnauthorizedAccessException("Windows cannot delete a read-only Git object");
        });
        var root = scope.TempDir();
        gitObject = Path.Combine(root, ".git", "objects", "ab", "fixture");
        Directory.CreateDirectory(Path.GetDirectoryName(gitObject)!);
        File.WriteAllText(gitObject, "git object");
        File.SetAttributes(gitObject, File.GetAttributes(gitObject) | FileAttributes.ReadOnly);
        try
        {
            await scope.DisposeAsync();
            Directory.Exists(root).ShouldBeFalse();
        }
        finally
        {
            if (File.Exists(gitObject))
                File.SetAttributes(gitObject, File.GetAttributes(gitObject) & ~FileAttributes.ReadOnly);
            await scope.DisposeAsync();
        }
    }

    [Test]
    public async Task unfinished_registered_work_retains_roots(CancellationToken cancellationToken)
    {
        using var timing = new CheckpointTimingHarness(nameof(unfinished_registered_work_retains_roots), "two-roots", cancellationToken);
        var clock = new ControlledTimeProvider();
        var scope = new CheckpointTestScope(cleanupClock: clock);
        var roots = new[] { scope.TempDir(), scope.TempDir() };
        foreach (var root in roots) File.WriteAllText(Path.Combine(root, "payload"), "keep");
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scope.Register(held.Task);
        var disposal = scope.DisposeAsync().AsTask();
        try
        {
            clock.Events.Any(e => e.Action == "create" && e.DueTime == TimeSpan.FromSeconds(10)).ShouldBeTrue();
            clock.Advance(TimeSpan.FromSeconds(10));
            var failure = await Should.ThrowAsync<IOException>(() => disposal.WaitAsync(timing.Token));
            failure.Message.ShouldContain("unfinished registered work");
            foreach (var root in roots)
            {
                File.ReadAllText(Path.Combine(root, "payload")).ShouldBe("keep", "unfinished-work-roots-retained");
                File.Exists(Path.Combine(root, CheckpointTestScope.MarkerName)).ShouldBeTrue("unfinished-work-roots-retained");
                File.Exists(IndexPath(root)).ShouldBeTrue("unfinished-work-roots-retained");
            }
        }
        finally
        {
            held.TrySetResult();
            using var cleanup = new CancellationTokenSource(CheckpointTimingHarness.CleanupBudget);
            await held.Task.WaitAsync(cleanup.Token);
            try { await disposal.WaitAsync(cleanup.Token); }
            catch (IOException) { }
            // A second safe teardown removes only the roots this scope owns.
            await scope.DisposeAsync();
        }
    }

    [Test]
    public async Task completed_faulted_work_reports_failure_and_deletes_roots()
    {
        var scope = new CheckpointTestScope();
        var roots = new[] { scope.TempDir(), scope.TempDir() };
        scope.Register(Task.FromException(new IOException("synthetic-registered-fault")));
        var failure = await Should.ThrowAsync<IOException>(async () => await scope.DisposeAsync(), "registered-fault-reported");
        failure.Message.Contains("synthetic-registered-fault", StringComparison.Ordinal).ShouldBeTrue("registered-fault-reported");
        foreach (var root in roots)
        {
            Directory.Exists(root).ShouldBeFalse("completed-work-roots-deleted");
            File.Exists(IndexPath(root)).ShouldBeFalse("completed-work-roots-deleted");
        }
    }

    [Test]
    public void allocation_requires_an_owner()
    {
        Should.Throw<InvalidOperationException>(() => new UnopenedProbe().Allocate());
    }

    [Test]
    public async Task root_is_registered_before_return()
    {
        var observed = false;
        await using var scope = new CheckpointTestScope(beforeReturn: (root, roots) =>
            observed = roots.Contains(root));
        var path = scope.TempDir();
        observed.ShouldBeTrue();
        File.Exists(Path.Combine(path, CheckpointTestScope.MarkerName)).ShouldBeTrue();
    }

    [Test]
    public async Task sealed_scope_awaits_registered_work()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = new CheckpointTestScope();
        var root = scope.TempDir();
        scope.Register(gate.Task);
        var disposal = scope.DisposeAsync().AsTask();
        Directory.Exists(root).ShouldBeTrue();
        disposal.IsCompleted.ShouldBeFalse();
        gate.SetResult();
        await disposal;
        Directory.Exists(root).ShouldBeFalse();
        File.Exists(Path.Combine(Path.GetTempPath(), ".checkpoint-temp-roots",
            Path.GetFileName(root) + ".json")).ShouldBeFalse();
        Should.Throw<InvalidOperationException>(() => scope.TempDir());
    }

    [Test]
    public async Task live_child_prevents_scope_deletion()
    {
        var probe = new UnknownProbe();
        var scope = new CheckpointTestScope(probe);
        var root = scope.TempDir();
        using var child = Process.GetCurrentProcess();
        scope.Register(child);
        try
        {
            var failure = await Should.ThrowAsync<IOException>(async () => await scope.DisposeAsync());
            failure.Message.ShouldContain("identity-unknown");
            Directory.Exists(root).ShouldBeTrue();
            File.Exists(IndexPath(root)).ShouldBeTrue("retained-root-stays-indexed");
        }
        finally
        {
            probe.Verdict = ProcessVerdict.Dead;
            await scope.DisposeAsync();
            Directory.Exists(root).ShouldBeFalse("released-after-dead-verdict");
            File.Exists(IndexPath(root)).ShouldBeFalse("released-root-unregistered");
        }
    }

    [Test]
    public async Task spawned_child_whose_pid_was_reused_is_gone_not_a_teardown_failure()
    {
        // Seen on Windows under checkpoint-tool lane churn: a registered child exited, the OS gave its
        // pid to another process, and teardown failed "child N: identity-reused" and kept the root.
        var probe = new UnknownProbe { Verdict = ProcessVerdict.ReusedPid };
        var scope = new CheckpointTestScope(probe);
        var root = scope.TempDir();
        // The current process stands in for the pid occupant: a kill attempt would end the run.
        using var child = Process.GetCurrentProcess();
        scope.Register(child);
        await scope.DisposeAsync();
        Directory.Exists(root).ShouldBeFalse();
        File.Exists(IndexPath(root)).ShouldBeFalse("released-root-unregistered");
    }

    [Test]
    public async Task synthetic_child_with_a_reused_pid_still_retains_the_root()
    {
        var probe = new UnknownProbe { Verdict = ProcessVerdict.ReusedPid };
        var scope = new CheckpointTestScope(probe);
        var root = scope.TempDir();
        scope.Register(new ProcessIdentityProbe().Current());
        try
        {
            var failure = await Should.ThrowAsync<IOException>(async () => await scope.DisposeAsync());
            failure.Message.ShouldContain("identity-reused");
            Directory.Exists(root).ShouldBeTrue();
        }
        finally
        {
            probe.Verdict = ProcessVerdict.Dead;
            await scope.DisposeAsync();
        }
    }

    [Test]
    public async Task canceled_test_gets_a_fresh_cleanup_token()
    {
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        var scope = new CheckpointTestScope();
        var root = scope.TempDir();
        await scope.DisposeAsync();
        canceled.IsCancellationRequested.ShouldBeTrue();
        Directory.Exists(root).ShouldBeFalse();
    }

    [Test]
    public async Task teardown_preserves_failure_and_attempts_other_roots()
    {
        string? denied = null;
        var deny = true;
        var scope = new CheckpointTestScope(beforeDelete: root =>
        {
            if (deny && root == denied) throw new IOException("delete-denied");
        });
        denied = scope.TempDir();
        var other = scope.TempDir();
        var failure = await Should.ThrowAsync<IOException>(async () =>
            await scope.DisposeAsync(new InvalidOperationException("original-assertion")));
        failure.Message.ShouldContain("original-assertion");
        failure.Message.ShouldContain("delete-denied");
        Directory.Exists(denied).ShouldBeTrue();
        Directory.Exists(other).ShouldBeFalse();
        File.Exists(IndexPath(denied)).ShouldBeTrue("retained-root-stays-indexed");
        File.Exists(IndexPath(other)).ShouldBeFalse("deleted-root-unregistered");
        deny = false;
        await scope.DisposeAsync();
        Directory.Exists(denied).ShouldBeFalse("denied-root-released");
        File.Exists(IndexPath(denied)).ShouldBeFalse("denied-root-unregistered");
    }

    [Test]
    public void marker_failure_rolls_back_empty_root()
    {
        string? root = null;
        var scope = new CheckpointTestScope(beforeMarker: path =>
        {
            root = path;
            throw new IOException("marker-write-failed");
        });
        Should.Throw<IOException>(() => scope.TempDir()).Message.ShouldContain("marker-write-failed");
        root.ShouldNotBeNull();
        Directory.Exists(root).ShouldBeFalse();
    }

    [Test]
    public async Task parallel_scopes_have_distinct_attempt_ownership()
    {
        await using var first = new CheckpointTestScope();
        await using var second = new CheckpointTestScope();
        var a = first.TempDir();
        var b = second.TempDir();
        a.ShouldNotBe(b);
        var markerA = JsonSerializer.Deserialize<CheckpointRootMarker>(File.ReadAllText(Path.Combine(a, CheckpointTestScope.MarkerName)))!;
        var markerB = JsonSerializer.Deserialize<CheckpointRootMarker>(File.ReadAllText(Path.Combine(b, CheckpointTestScope.MarkerName)))!;
        markerA.AttemptId.ShouldNotBe(markerB.AttemptId);
        markerA.RootId.ShouldNotBe(markerB.RootId);
    }

    [Test]
    public async Task owned_disposal_does_not_require_dead_test_host()
    {
        var scope = new CheckpointTestScope();
        var root = scope.TempDir();
        new ProcessIdentityProbe().Observe(new ProcessIdentityProbe().Current()).Verdict.ShouldBe(ProcessVerdict.AliveSame);
        await scope.DisposeAsync();
        Directory.Exists(root).ShouldBeFalse();
    }

    private static string IndexPath(string root) => Path.Combine(Path.GetTempPath(), ".checkpoint-temp-roots", Path.GetFileName(root) + ".json");

    private sealed class UnopenedProbe : CheckpointTestBase
    {
        public string Allocate() => TempDir();
    }

    private sealed class UnknownProbe : ProcessIdentityProbe
    {
        public ProcessVerdict Verdict = ProcessVerdict.Unknown;

        public override ProcessObservation Observe(ProcessIdentity? expected) =>
            new(Verdict, Verdict switch
            {
                ProcessVerdict.Dead => "identity-dead",
                ProcessVerdict.ReusedPid => "identity-reused",
                _ => "identity-unknown",
            });
    }
}
