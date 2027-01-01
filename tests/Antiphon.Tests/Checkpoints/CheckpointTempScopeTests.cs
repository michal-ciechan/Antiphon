using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Antiphon.Checkpoints;
using Antiphon.TestSupport;
using Shouldly;
using TUnit.Core;
using Antiphon.Tests.TestHelpers;

namespace Antiphon.Tests.Checkpoints;

[Category("Unit")]
public sealed class CheckpointTempScopeTests : CheckpointTestBase
{
    [Test]
    public void shared_cleanup_retries_a_sharing_violation_after_partial_deletion()
    {
        var root = TempDir();
        var staged = Directory.CreateDirectory(Path.Combine(root, "staged")).FullName;
        var first = Path.Combine(staged, "first");
        File.WriteAllText(first, "partial");
        var attempts = 0;
        ReadOnlyDirectory.Delete(staged, (path, recursive) =>
        {
            if (++attempts == 1) File.Delete(first);
            if (attempts <= 2) throw new IOException("held.dll", unchecked((int)0x80070020));
            Directory.Delete(path, recursive);
        });
        attempts.ShouldBe(3);
        Directory.Exists(staged).ShouldBeFalse();
    }

    [Test]
    public async Task teardown_retries_only_sharing_errors_and_unregisters_on_success()
    {
        var attempts = 0;
        var scope = new CheckpointTestScope(beforeDelete: _ =>
        {
            if (++attempts <= 2) throw new IOException("held.dll", unchecked((int)0x80070020));
        });
        var root = scope.TempDir();
        try
        {
            await scope.DisposeAsync();
            attempts.ShouldBe(3);
            Directory.Exists(root).ShouldBeFalse();
            File.Exists(IndexPath(root)).ShouldBeFalse();
        }
        finally
        {
            attempts = 3;
            await scope.DisposeAsync();
        }
    }

    [Test]
    public async Task teardown_reports_persistent_sharing_and_keeps_the_root_indexed()
    {
        var held = true;
        var attempts = 0;
        var scope = new CheckpointTestScope(beforeDelete: _ =>
        {
            attempts++;
            if (held) throw new IOException("held.dll", unchecked((int)0x80070020));
        });
        var root = scope.TempDir();
        try
        {
            var failure = await Should.ThrowAsync<IOException>(async () => await scope.DisposeAsync());
            attempts.ShouldBeGreaterThan(1);
            failure.Message.ShouldContain("held.dll");
            failure.Message.ShouldContain("holder");
            Directory.Exists(root).ShouldBeTrue();
            File.Exists(IndexPath(root)).ShouldBeTrue();
        }
        finally
        {
            held = false;
            await scope.DisposeAsync();
        }
    }

    [Test]
    public void ordinary_delete_failures_are_not_retried()
    {
        var attempts = 0;
        var error = new IOException("disk full", unchecked((int)0x80070070));
        Should.Throw<IOException>(() => ReadOnlyDirectory.Delete(TempDir(), (_, _) =>
        {
            attempts++;
            throw error;
        })).ShouldBeSameAs(error);
        attempts.ShouldBe(1);
    }

    [Test]
    public void attributes_cleared_callers_retry_access_denied()
    {
        // NightlyFixture and CheckpointTestScope pass attributesCleared and skip the attribute walk.
        var root = TempDir();
        var attempts = 0;
        ReadOnlyDirectory.Delete(root, (path, recursive) =>
        {
            if (++attempts <= 2) throw new UnauthorizedAccessException("Access is denied");
            Directory.Delete(path, recursive);
        }, attributesCleared: true);
        attempts.ShouldBe(3);
        Directory.Exists(root).ShouldBeFalse();
    }

    [Test]
    public void access_denied_hresult_is_retried_like_a_sharing_violation()
    {
        var root = TempDir();
        var attempts = 0;
        ReadOnlyDirectory.Delete(root, (path, recursive) =>
        {
            if (++attempts == 1) throw new IOException("Access is denied", unchecked((int)0x80070005));
            Directory.Delete(path, recursive);
        }, attributesCleared: true);
        attempts.ShouldBe(2);
        Directory.Exists(root).ShouldBeFalse();
    }

    [Test]
    public void persistent_access_denied_names_the_holder()
    {
        var root = TempDir();
        var error = Should.Throw<IOException>(() => ReadOnlyDirectory.Delete(root, (_, _) =>
            throw new UnauthorizedAccessException("Access is denied"), attributesCleared: true));
        error.Message.ShouldContain("Access is denied");
        error.Message.ShouldContain("0x80070005");
        error.Message.ShouldContain("holder");
        error.InnerException.ShouldBeOfType<UnauthorizedAccessException>();
        Directory.Exists(root).ShouldBeTrue();
    }

    [Test]
    public async Task teardown_retries_access_denied_after_attributes_were_cleared()
    {
        var attempts = 0;
        var scope = new CheckpointTestScope(beforeDelete: _ =>
        {
            if (++attempts <= 2) throw new UnauthorizedAccessException("Access is denied");
        });
        var root = scope.TempDir();
        await scope.DisposeAsync();
        attempts.ShouldBe(3);
        Directory.Exists(root).ShouldBeFalse();
    }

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
    public async Task teardown_retains_a_root_that_holds_a_nested_link_and_never_enters_it()
    {
        var target = TempDir();
        File.WriteAllText(Path.Combine(target, "sentinel"), "outside");
        var scope = new CheckpointTestScope();
        var root = scope.TempDir();
        File.WriteAllText(Path.Combine(root, "payload"), "inside");
        var link = Path.Combine(root, "a", "b", "link");
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        DirectoryLinkHelper.Create(link, target);
        try
        {
            var failure = await Should.ThrowAsync<IOException>(async () => await scope.DisposeAsync());
            failure.Message.ShouldContain("linked or incomplete root inventory", Case.Sensitive, "linked-root-refused");
            File.ReadAllText(Path.Combine(root, "payload")).ShouldBe("inside", "linked-root-retained");
            File.ReadAllText(Path.Combine(target, "sentinel")).ShouldBe("outside", "link-target-untouched");
        }
        finally
        {
            // The link itself, never its target.
            if (Directory.Exists(link)) Directory.Delete(link);
        }
        await scope.DisposeAsync();
        Directory.Exists(root).ShouldBeFalse("unlinked-root-released");
        File.ReadAllText(Path.Combine(target, "sentinel")).ShouldBe("outside", "link-target-untouched");
    }

    [Test]
    public async Task teardown_retains_a_root_whose_nested_run_custody_is_invalid()
    {
        var scope = new CheckpointTestScope();
        var root = scope.TempDir();
        var journal = Path.Combine(root, "x", "run", RunOwnershipStore.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(journal)!);
        File.WriteAllText(journal, "not a run ownership record");
        // A hidden, system folder is still walked: the tree check skips no attribute.
        var hidden = new DirectoryInfo(Path.Combine(root, "x"));
        hidden.Attributes |= FileAttributes.Hidden | FileAttributes.System;
        var failure = await Should.ThrowAsync<IOException>(async () => await scope.DisposeAsync());
        failure.Message.ShouldContain("invalid nested run custody", Case.Sensitive, "nested-custody-refused");
        File.Exists(journal).ShouldBeTrue("nested-custody-root-retained");
        File.Delete(journal);
        await scope.DisposeAsync();
        Directory.Exists(root).ShouldBeFalse("released-after-custody-removed");
    }

    [Test]
    [SupportedOSPlatform("windows")]
    public async Task teardown_retains_a_root_with_a_nested_folder_it_cannot_list()
    {
        NativeWindowsGate.Require("Windows ACL deny");
        var scope = new CheckpointTestScope();
        var root = scope.TempDir();
        var closed = new DirectoryInfo(Path.Combine(root, "a", "closed"));
        closed.Create();
        File.WriteAllText(Path.Combine(closed.FullName, "payload"), "inside");
        using var identity = WindowsIdentity.GetCurrent();
        var deny = new FileSystemAccessRule(identity.User!, FileSystemRights.ListDirectory, AccessControlType.Deny);
        var acl = closed.GetAccessControl();
        acl.AddAccessRule(deny);
        closed.SetAccessControl(acl);
        try
        {
            Should.Throw<UnauthorizedAccessException>(() => Directory.EnumerateFileSystemEntries(closed.FullName).ToList(),
                "deny-ace-effective");
            var failure = await Should.ThrowAsync<IOException>(async () => await scope.DisposeAsync());
            failure.Message.ShouldContain("linked or incomplete root inventory", Case.Sensitive, "unlistable-root-refused");
            Directory.Exists(closed.FullName).ShouldBeTrue("unlistable-root-retained");
        }
        finally
        {
            var restore = closed.GetAccessControl();
            restore.RemoveAccessRuleSpecific(deny);
            closed.SetAccessControl(restore);
        }
        await scope.DisposeAsync();
        Directory.Exists(root).ShouldBeFalse("listable-root-released");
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
        File.Exists(Path.Combine(CheckpointTestTemp.Root, ".checkpoint-temp-roots",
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

    // Group-110 round 30: the shallow root's switch and fallbacks.
    [Test]
    public void shallow_root_declines_opt_out_caller_temp_errors_and_other_platforms()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var defaultTemp = Path.Combine(string.IsNullOrEmpty(local) ? Path.GetTempPath() : local, "Temp");
        if (!OperatingSystem.IsWindows())
        {
            CheckpointTestTemp.Choose(null, Path.GetTempPath(), local, null, create: false).Declined.ShouldBe("platform");
            CheckpointTestTemp.Root.ShouldBe(Path.GetTempPath());
            return;
        }
        CheckpointTestTemp.Choose("0", defaultTemp, local, "C:", create: false).ShouldBe(new CheckpointTestTemp.Choice(null, "switch"));
        CheckpointTestTemp.Choose(null, TempDir(), local, "C:", create: false).ShouldBe(new CheckpointTestTemp.Choice(null, "caller-temp"));
        CheckpointTestTemp.Choose(null, defaultTemp, local, "", create: false).Declined.ShouldBe("no-system-drive");
        CheckpointTestTemp.Choose("relative", defaultTemp, local, "C:", create: true).Declined.ShouldBe("not-local-absolute");
        CheckpointTestTemp.Choose(@"\\server\share\roots", defaultTemp, local, "C:", create: true).Declined.ShouldBe("not-local-absolute");
        CheckpointTestTemp.Choose(@"C:\", defaultTemp, local, "C:", create: true).Declined.ShouldBe("drive-root");
        // Any error while proving the folder falls back to %TEMP%: an invalid temp path throws in GetFullPath.
        CheckpointTestTemp.Choose(null, "bad\0temp", local, "C:", create: true)
            .ShouldBe(new CheckpointTestTemp.Choice(null, "error ArgumentException"));
        // This host's choice: admitted means the configured folder (the override, else %SystemDrive%\antiphon-checkpoint-tests),
        // declined means the OS temp root; and the default scope allocates directly under it.
        var setting = Environment.GetEnvironmentVariable(CheckpointTestTemp.Variable);
        var expected = CheckpointTestTemp.Declined is not null ? Path.GetTempPath()
            : !string.IsNullOrEmpty(setting) ? setting
            : Environment.GetEnvironmentVariable("SystemDrive") + "\\" + CheckpointTestTemp.ShallowName;
        Path.TrimEndingDirectorySeparator(CheckpointTestTemp.Root)
            .ShouldBe(Path.TrimEndingDirectorySeparator(Path.GetFullPath(expected)), StringCompareShould.IgnoreCase);
        Path.GetDirectoryName(TempDir())!
            .ShouldBe(Path.TrimEndingDirectorySeparator(CheckpointTestTemp.Root), StringCompareShould.IgnoreCase);
    }

    [Test]
    [SupportedOSPlatform("windows")]
    public void shallow_root_creates_an_owner_only_folder_and_admits_it_again()
    {
        NativeWindowsGate.Require("Windows ACL ownership");
        var candidate = Path.Combine(TempDir(), "shallow");
        CheckpointTestTemp.Admit(candidate, create: false).ShouldBe("absent");
        Directory.Exists(candidate).ShouldBeFalse();
        CheckpointTestTemp.Admit(candidate, create: true).ShouldBeNull();
        var acl = new DirectoryInfo(candidate).GetAccessControl();
        acl.AreAccessRulesProtected.ShouldBeTrue();
        using var identity = WindowsIdentity.GetCurrent();
        var allowed = new[] { identity.User!, identity.Owner ?? identity.User!, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) };
        foreach (FileSystemAccessRule rule in acl.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            allowed.ShouldContain((SecurityIdentifier)rule.IdentityReference);
        CheckpointTestTemp.Admit(candidate, create: true).ShouldBeNull();
        // The override is created and checked the same way as the default folder.
        var named = Path.Combine(Path.GetDirectoryName(candidate)!, "named");
        CheckpointTestTemp.Choose(named, Path.GetTempPath(), null, null, create: true)
            .ShouldBe(new CheckpointTestTemp.Choice(named, null));
        new DirectoryInfo(named).GetAccessControl().AreAccessRulesProtected.ShouldBeTrue();
        // "foreign-owner" (a folder another account owns) needs a second account and is not exercised here.
    }

    [Test]
    [SupportedOSPlatform("windows")]
    public void shallow_root_refuses_inherited_or_shared_acl_file_link_and_repository()
    {
        NativeWindowsGate.Require("Windows ACL ownership and junctions");
        var sandbox = TempDir();
        var plain = Directory.CreateDirectory(Path.Combine(sandbox, "plain")).FullName;
        CheckpointTestTemp.Admit(plain, create: false).ShouldBe("inherited-acl");
        CheckpointTestTemp.Choose(plain, Path.GetTempPath(), null, null, create: true).ShouldBe(new CheckpointTestTemp.Choice(null, "inherited-acl"));
        var shared = Path.Combine(sandbox, "shared");
        CheckpointTestTemp.Admit(shared, create: true).ShouldBeNull();
        var info = new DirectoryInfo(shared);
        var acl = info.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Modify, AccessControlType.Allow));
        info.SetAccessControl(acl);
        info.GetAccessControl().AreAccessRulesProtected.ShouldBeTrue();
        CheckpointTestTemp.Admit(shared, create: false).ShouldBe("shared-acl");
        var file = Path.Combine(sandbox, "file");
        File.WriteAllText(file, "not a folder");
        CheckpointTestTemp.Admit(file, create: true).ShouldBe("not-directory");
        var repository = Path.Combine(sandbox, "repository");
        Directory.CreateDirectory(Path.Combine(repository, ".git"));
        CheckpointTestTemp.Admit(Path.Combine(repository, "inner"), create: true).ShouldBe("inside-repository");
        Directory.Exists(Path.Combine(repository, "inner")).ShouldBeFalse("refused before creation");
        CheckpointTestTemp.Admit(repository, create: false).ShouldBe("inside-repository");
        var link = Path.Combine(sandbox, "link");
        DirectoryLinkHelper.Create(link, plain);
        try
        {
            CheckpointTestTemp.Admit(link, create: false).ShouldBe("linked");
            CheckpointTestTemp.Admit(Path.Combine(link, "child"), create: true).ShouldBe("linked-ancestor");
            Directory.Exists(Path.Combine(plain, "child")).ShouldBeFalse();
            CheckpointTestTemp.Choose(link, Path.GetTempPath(), null, null, create: false).ShouldBe(new CheckpointTestTemp.Choice(null, "linked"));
        }
        finally
        {
            // The link itself, never its target; the scope's tree check refuses a root that still holds a link.
            Directory.Delete(link);
        }
    }

    private static string IndexPath(string root) => Path.Combine(CheckpointTestTemp.Root, ".checkpoint-temp-roots", Path.GetFileName(root) + ".json");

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
