using System.Diagnostics;
using System.Text.RegularExpressions;
using Antiphon.Build;
using Antiphon.Checkpoints;
using Antiphon.TestSupport;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

/// <summary>
/// CARD-1981. A checkpoint-tool dotnet child must see a private lease TMPDIR and must not
/// leave the SDK's 6-character directory in that directory or in the parent /tmp.
/// </summary>
[Category("Integration")]
[ParallelLimiter<CheckpointToolSpawnLimit>]
public sealed class C1981LeaseTempDriverTests : CheckpointTestBase
{
    private static readonly Regex LeasePath = new("^/tmp/aslot-[0-9a-f]{8}$", RegexOptions.CultureInvariant);
    private static readonly Regex TopLevelSdk = new("^/tmp/[A-Za-z0-9]{6}$", RegexOptions.CultureInvariant);
    private static readonly Regex NestedSdk = new("^/tmp/aslot-[0-9a-f]{8}/[A-Za-z0-9]{6}$", RegexOptions.CultureInvariant);
    private static readonly Regex Six = new("^[A-Za-z0-9]{6}$", RegexOptions.CultureInvariant);

    [Test]
    [NativeLinuxOnly("CARD-1981 the SDK temp leak was observed on Linux only")]
    [Timeout(60_000)]
    public async Task C1981_dotnet_child_tmpdir_is_removed_with_the_lease()
    {
        var root = TempDir();
        var shim = Path.Combine(root, "dotnet-shim.ps1");
        await File.WriteAllTextAsync(shim, @"
            $rootDir = [string]$env:TMPDIR
            if ([string]::IsNullOrWhiteSpace($rootDir)) { $rootDir = '/tmp' }
            $alphabet = 'abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789'
            $sdk = ''
            for ($n = 0; $n -lt 8; $n++) {
                $chars = New-Object char[] 6
                for ($c = 0; $c -lt 6; $c++) { $chars[$c] = $alphabet[(Get-Random -Maximum 62)] }
                $candidate = Join-Path $rootDir (-join $chars)
                if (-not (Test-Path -LiteralPath $candidate)) { $sdk = $candidate; break }
            }
            New-Item -ItemType Directory -Path $sdk | Out-Null
            Write-Output ('TMPDIR=' + $env:TMPDIR)
            Write-Output ('TEMP=' + $env:TEMP)
            Write-Output ('TMP=' + $env:TMP)
            Write-Output ('SDKDIR=' + $sdk)
            exit 0
            ");

        var parentBefore = Environment.GetEnvironmentVariable("TMPDIR");
        var before = SixCharTemps();
        string? sdk = null;
        try
        {
            var driver = new ProcessDriver { DotnetShim = shim };
            var result = await driver.RunAsync(new DriverRequest("dotnet", ["build"], root), CancellationToken.None);
            result.ExitCode.ShouldBe(0, result.Stdout + result.Stderr);
            Environment.GetEnvironmentVariable("TMPDIR").ShouldBe(parentBefore);
            var tmpdir = Value(result.Stdout, "TMPDIR=");
            sdk = Value(result.Stdout, "SDKDIR=");
            tmpdir.ShouldMatch(LeasePath.ToString(), "leased dotnet child TMPDIR");
            tmpdir.Length.ShouldBeLessThan(60);
            LeasePath.IsMatch(Value(result.Stdout, "TEMP=")).ShouldBeFalse();
            LeasePath.IsMatch(Value(result.Stdout, "TMP=")).ShouldBeFalse();
            Directory.Exists(sdk).ShouldBeFalse("the lease removes the sdk scratch with the private directory");
            Directory.Exists(tmpdir).ShouldBeFalse();
            SixCharTemps().Except(before).ShouldBeEmpty("parent /tmp gained a six-character directory");
        }
        finally
        {
            RemoveExactSdk(sdk);
        }
    }

    [Test]
    [NativeLinuxOnly("CARD-0873 private lease TMPDIR and detached process identity require Linux")]
    [Timeout(5_000)]
    public async Task Dispose_stops_the_detached_pty_host_and_child_but_spares_a_peer(CancellationToken cancellationToken)
    {
        using var lease = LeaseTempDirectory.TryCreate().ShouldNotBeNull();
        using var peer = Process.Start(new ProcessStartInfo("sleep", ["60"])
        {
            WorkingDirectory = lease.DirectoryPath,
            Environment = { ["TMPDIR"] = lease.DirectoryPath },
        })!;
        try
        {
            using var host = StartDetachedHost(lease.DirectoryPath);
            try
            {
                var child = int.Parse((await host.StandardOutput.ReadLineAsync(cancellationToken))!);
                // The shell reports the PID at fork. Until exec, the child can still look like a pty host.
                var command = $"/proc/{child}/cmdline";
                while (!(await File.ReadAllTextAsync(command, cancellationToken)).StartsWith("sleep\0", StringComparison.Ordinal))
                    await Task.Delay(20, cancellationToken);
                RunsStill(child).ShouldBeTrue();
                host.HasExited.ShouldBeFalse();
                peer.HasExited.ShouldBeFalse();

                lease.Dispose();

                RunsStill(child).ShouldBeFalse("the detached host's child outlived the lease");
                host.HasExited.ShouldBeTrue();
                peer.HasExited.ShouldBeFalse("a build server can share the lease TMPDIR");
            }
            finally { if (!host.HasExited) host.Kill(true); }
        }
        finally { if (!peer.HasExited) peer.Kill(); }
    }

    [Test]
    [NativeLinuxOnly("CARD-0873 private lease TMPDIR and detached process identity require Linux")]
    [Timeout(5_000)]
    public async Task Dispose_spares_the_pty_host_of_another_lease(CancellationToken cancellationToken)
    {
        using var other = LeaseTempDirectory.TryCreate().ShouldNotBeNull();
        using var lease = LeaseTempDirectory.TryCreate().ShouldNotBeNull();
        other.DirectoryPath.ShouldNotBe(lease.DirectoryPath);
        using var host = StartDetachedHost(other.DirectoryPath);
        try
        {
            var child = int.Parse((await host.StandardOutput.ReadLineAsync(cancellationToken))!);
            host.HasExited.ShouldBeFalse();
            RunsStill(child).ShouldBeTrue();

            lease.Dispose();

            Directory.Exists(lease.DirectoryPath).ShouldBeFalse();
            host.HasExited.ShouldBeFalse();
            RunsStill(child).ShouldBeTrue();
        }
        finally { if (!host.HasExited) host.Kill(true); }
    }

    // Same Linux session boundary and argv[0] as the detached apphost, without a runner or agent.
    private static Process StartDetachedHost(string path)
    {
        var host = Path.Combine(path, "Antiphon.PtyHost");
        File.CreateSymbolicLink(host, "/bin/sh");
        return Process.Start(new ProcessStartInfo("setsid", [host, "-c", "sleep 60 & echo $!; wait"])
        {
            WorkingDirectory = path,
            Environment = { ["TMPDIR"] = path },
            RedirectStandardOutput = true,
        })!;
    }

    [Test]
    [NativeLinuxOnly("CARD-1981 the SDK temp leak was observed on Linux only")]
    [Timeout(30_000)]
    public void C1981_lease_dispose_does_not_follow_a_replaced_symlink()
    {
        var type = typeof(ProcessDriver).Assembly.GetType("Antiphon.Build.LeaseTempDirectory");
        type.ShouldNotBeNull();
        var created = type.GetMethod("TryCreate")!.Invoke(null, null);
        created.ShouldNotBeNull();
        var path = (string)created.GetType().GetProperty("DirectoryPath")!.GetValue(created)!;
        LeasePath.IsMatch(path).ShouldBeTrue();
        var outside = Path.Combine(TempDir(), "outside");
        Directory.CreateDirectory(outside);
        var kept = Path.Combine(outside, "keep.txt");
        File.WriteAllText(kept, "keep");
        File.Delete(Path.Combine(path, ".lease"));
        Directory.Delete(path);
        Directory.CreateSymbolicLink(path, outside);
        try
        {
            ((IDisposable)created).Dispose();
            File.ReadAllText(kept).ShouldBe("keep");
            Directory.Exists(outside).ShouldBeTrue();
            new DirectoryInfo(path).LinkTarget.ShouldBe(outside);
        }
        finally
        {
            var link = new DirectoryInfo(path);
            if (link.Exists && link.LinkTarget is not null && LeasePath.IsMatch(path))
                link.Delete();
        }
    }

    [Test]
    [NativeLinuxOnly("CARD-1981 the SDK temp leak was observed on Linux only")]
    [Timeout(60_000)]
    public async Task A_lease_goes_when_its_process_is_terminated(CancellationToken cancellationToken)
    {
        // timeout and an agent's tool limit end a run with SIGTERM: the runtime exits without running any finally.
        using var owner = Process.Start(new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command",
            "Add-Type -Path '" + typeof(ProcessDriver).Assembly.Location + "'; "
            + "$env:TMPDIR = [Antiphon.Build.LeaseTempDirectory]::TryCreate().DirectoryPath; [Console]::Out.WriteLine($env:TMPDIR); "
            + "[Console]::Out.WriteLine((Start-Process sleep 50 -PassThru).Id); Start-Sleep 50"])
        { RedirectStandardOutput = true, UseShellExecute = false })!;
        try
        {
            var path = (await owner.StandardOutput.ReadLineAsync(cancellationToken))!;
            path.ShouldMatch(LeasePath.ToString());
            Directory.Exists(path).ShouldBeTrue();
            var child = int.Parse((await owner.StandardOutput.ReadLineAsync(cancellationToken))!);
            Directory.Exists("/proc/" + child).ShouldBeTrue();
            Directory.CreateDirectory(Path.Combine(path, "aB3dE9"));

            using (var kill = Process.Start("kill", ["-TERM", owner.Id.ToString()])) await kill.WaitForExitAsync(cancellationToken);
            await owner.WaitForExitAsync(cancellationToken);

            Directory.Exists(path).ShouldBeFalse();
            RunsStill(child).ShouldBeFalse("no child goes on with its TMPDIR gone");
        }
        finally { if (!owner.HasExited) owner.Kill(true); }
    }

    // A zombie waits only for its reaper: a container's first process may take a while.
    private static bool RunsStill(int pid)
    {
        try { return !File.ReadAllText("/proc/" + pid + "/stat").Contains(") Z ", StringComparison.Ordinal); }
        catch (IOException) { return false; }
    }

    [Test]
    [NativeLinuxOnly("CARD-1981 the SDK temp leak was observed on Linux only")]
    [Timeout(60_000)]
    public async Task Termination_cancels_a_checkpoint_command_as_an_interrupt_does(CancellationToken cancellationToken)
    {
        // The cancelled command stops its child and then removes the child's lease (ProcessDriver). So the child still runs
        // when the command sees the cancellation; the lease's own SIGTERM watch must not come first.
        using var tool = Process.Start(new ProcessStartInfo("pwsh", ["-NoProfile", "-NonInteractive", "-Command",
            "Add-Type -Path '" + typeof(ProcessDriver).Assembly.Location + "'; "
            + "$working = { param($token) $env:TMPDIR = [Antiphon.Build.LeaseTempDirectory]::TryCreate().DirectoryPath; $child = Start-Process sleep 50 -PassThru; "
            + "[Console]::Out.WriteLine('working'); while (-not $token.IsCancellationRequested) { Start-Sleep -Milliseconds 20 }; "
            + "[Console]::Out.WriteLine($child.HasExited ? 'child gone' : 'child runs'); "
            + "$runtime = [Antiphon.Checkpoints.CheckpointApp+Runtime]::new(); $runtime.CancellationToken = $token; $runtime }; "
            + "exit [Antiphon.Checkpoints.Program]::MainAsync([string[]]@('status'), $null, $working).Result"])
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
        try
        {
            (await tool.StandardOutput.ReadLineAsync(cancellationToken)).ShouldBe("working");
            using (var kill = Process.Start("kill", ["-TERM", tool.Id.ToString()])) await kill.WaitForExitAsync(cancellationToken);
            var error = await tool.StandardError.ReadToEndAsync(cancellationToken);
            await tool.WaitForExitAsync(cancellationToken);

            tool.ExitCode.ShouldBe(ExitCodes.Canceled, error);
            error.ShouldContain("canceled: caller-requested");
            (await tool.StandardOutput.ReadLineAsync(cancellationToken)).ShouldBe("child runs");
        }
        finally { if (!tool.HasExited) tool.Kill(true); }
    }

    [Test]
    [NativeLinuxOnly("CARD-1981 the SDK temp leak was observed on Linux only")]
    [Timeout(30_000)]
    public void Stopping_an_executor_removes_its_leases_and_no_others()
    {
        // checkpoints stop kills the executor outright, so nothing in it can clean up.
        using var executor = Process.Start("sleep", ["25"]);
        var type = typeof(ProcessDriver).Assembly.GetType("Antiphon.Build.LeaseTempDirectory", throwOnError: true)!;
        using var own = (IDisposable)type.GetMethod("TryCreate")!.Invoke(null, null)!;
        using var killed = (IDisposable)type.GetMethod("TryCreate")!.Invoke(null, null)!;
        static string PathOf(IDisposable lease) => (string)lease.GetType().GetProperty("DirectoryPath")!.GetValue(lease)!;
        var marker = Path.Combine(PathOf(killed), ".lease");
        var token = File.ReadAllText(marker);
        token.ShouldEndWith(" " + Environment.ProcessId);
        File.WriteAllText(marker, token[..token.IndexOf(' ')] + " " + executor.Id);
        File.WriteAllText(Path.Combine(PathOf(killed), "left"), "x");
        var identity = new ProcessIdentityProbe().Capture(executor.Id).ShouldNotBeNull();

        new ProcessControl().StopAndWait(identity, TimeSpan.FromSeconds(10)).ShouldBeTrue();

        Directory.Exists(PathOf(killed)).ShouldBeFalse();
        Directory.Exists(PathOf(own)).ShouldBeTrue();
    }

    private static string Value(string stdout, string prefix)
    {
        var line = stdout.ReplaceLineEndings("\n").Split('\n').Single(item => item.StartsWith(prefix, StringComparison.Ordinal));
        return line[prefix.Length..];
    }

    private static HashSet<string> SixCharTemps()
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var dir in Directory.EnumerateDirectories("/tmp"))
        {
            var name = Path.GetFileName(dir);
            if (!Six.IsMatch(name))
                continue;
            var info = new DirectoryInfo(dir);
            if (info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                continue;
            names.Add(name);
        }
        return names;
    }

    private static void RemoveExactSdk(string? sdk)
    {
        if (string.IsNullOrEmpty(sdk) || (!TopLevelSdk.IsMatch(sdk) && !NestedSdk.IsMatch(sdk)))
            return;
        var info = new DirectoryInfo(sdk);
        if (!info.Exists || info.LinkTarget is not null || info.Attributes.HasFlag(FileAttributes.ReparsePoint))
            return;
        if (info.EnumerateFileSystemInfos().Any())
            return;
        info.Delete();
    }
}
