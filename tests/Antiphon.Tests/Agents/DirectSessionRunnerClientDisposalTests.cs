using System.Diagnostics;
using System.Management;
using System.Security.Cryptography;
using Antiphon.Agents.Pty;
using Antiphon.PtyHost.Protocol;
using Antiphon.PtyHost.Client;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
public class DirectSessionRunnerClientDisposalTests
{
    // Review 8f467d8d CP-7 (Grok, False): a host reaped between the /proc/<pid>/stat open and its read
    // makes the read fail ESRCH (an IOException, not FileNotFound). The wait phase reported that as
    // "process observation Unknown: IOException" although the host was gone. Only that vanish is Dead;
    // any other read failure stays an unknown observation. Windows has no /proc: there the reader
    // reaps the real child and then raises the same Linux errno to exercise the classification.
    [Test]
    [Arguments("reaped-mid-read")]
    [Arguments("other-io-fault")]
    public async Task Observation_of_a_process_reaped_between_stat_open_and_read_is_dead(string scenario)
    {
        const int Esrch = 3, Eio = 5;
        var start = OperatingSystem.IsWindows()
            ? new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe")) { ArgumentList = { "/d", "/q", "/c", "ping -n 60 127.0.0.1 >nul" } }
            : new ProcessStartInfo("/bin/sleep") { ArgumentList = { "60" } };
        start.UseShellExecute = false;
        using var child = Process.Start(start) ?? throw new InvalidOperationException("observation_child_start_failed");
        try
        {
            var identity = new TestOwnedPtyHost.ProcessIdentity(child.Id, 1, DateTime.UtcNow, start.FileName);
            string ReapBetweenOpenAndRead(int pid)
            {
                pid.ShouldBe(child.Id);
                if (!OperatingSystem.IsLinux())
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit();
                    throw new IOException("No such process", Esrch);
                }
                using var stream = File.OpenRead($"/proc/{pid}/stat");
                child.Kill();
                child.WaitForExit(); // The runtime's SIGCHLD handling reaps its own child.
                using var reader = new StreamReader(stream);
                return reader.ReadToEnd();
            }
            string FailWhileAlive(int pid) => throw new IOException("Input/output error", Eio);
            if (scenario == "reaped-mid-read")
            {
                TestOwnedPtyHost.ObserveProcess(identity, ReapBetweenOpenAndRead).State
                    .ShouldBe(TestOwnedPtyHost.State.Dead, "reaped-between-open-and-read");
                return;
            }
            var failure = Should.Throw<IOException>(() => TestOwnedPtyHost.ObserveProcess(identity, FailWhileAlive));
            failure.ShouldNotBeOfType<FileNotFoundException>("an unexplained read failure is not proof of exit");
            child.HasExited.ShouldBeFalse();
        }
        finally
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    [Test]
    public async Task Lingering_exited_host_is_reaped_before_the_cleanup_returns()
    {
        var root = Path.Combine(Path.GetTempPath(), "c1020-linger-" + Guid.NewGuid().ToString("N"));
        var hostRoot = Path.Combine(root, "pty-hosts");
        var manifestDir = Path.Combine(hostRoot, "manifests");
        var session = Guid.NewGuid();
        Directory.CreateDirectory(Path.Combine(hostRoot, "logs"));
        var launcher = new PtyHostLauncher(new ShadowCopyStore(Path.Combine(hostRoot, "bin")), AppContext.BaseDirectory);
        OwnedPtyWitness? witness = null;
        PtyHostClient? pipe = null;
        var owned = new TestOwnedPtyHost(hostRoot);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var hostPid = await launcher.LaunchDetachedAsync(session, manifestDir,
            Path.Combine(hostRoot, "logs", session.ToString("N") + ".log"),
            lingerTtl: TimeSpan.FromSeconds(72), ptyBackend: OperatingSystem.IsWindows() ? "modern" : null, ct: deadline.Token);
        // The fallback below owns exactly this launcher-returned process and generation.
        using var emergencyHost = Process.GetProcessById(hostPid);
        try
        {
            pipe = await PtyHostClient.ConnectAsync(PtyHostProtocol.PipeNameFor(session), TimeSpan.FromSeconds(15), deadline.Token);
            var shell = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/sh";
            await pipe.LaunchAsync(new LaunchMessage(shell,
                OperatingSystem.IsWindows() ? ["/d", "/q"] : [], new Dictionary<string, string>(), root, 120, 30, 0, false,
                Path.Combine(root, "ansi.log")), deadline.Token);
            await pipe.AttachAsync(0, deadline.Token);
            witness = await OwnedPtyWitness.CaptureAsync(manifestDir, session, deadline.Token);
            owned.Capture(session, SessionBackends.PtyHost, false);
            var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            pipe.OnExited += _ => exited.TrySetResult();
            await pipe.KillAsync(TimeSpan.FromSeconds(2), deadline.Token);
            await exited.Task.WaitAsync(deadline.Token);
            await pipe.DisposeAsync();
            pipe = null; // Deliberately no Shutdown: exercise deterministic linger.
            OwnedPtyWitness.Exited(emergencyHost).ShouldBeFalse("linger-live-before-cleanup");
            File.Delete(PtyHostManifest.PathFor(manifestDir, session));
            var started = Stopwatch.StartNew();
            Exception? failure = null;
            try { await owned.DisposeAsync(true, () => { }, _ => Task.CompletedTask, () => Task.CompletedTask); }
            catch (Exception ex) { failure = ex; }
            OwnedPtyWitness.Exited(emergencyHost).ShouldBeTrue("fallback-host-exited");
            witness.AssertExited();
            started.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "cleanup-before-ttl");
            failure.ShouldBeNull();
            witness.Release();
            Directory.Delete(root, true);
            Directory.Exists(root).ShouldBeFalse("private-tree-deletable");
        }
        finally
        {
            if (pipe is not null) await pipe.DisposeAsync();
            if (witness is not null) await witness.DisposeAsync();
            if (!OwnedPtyWitness.Exited(emergencyHost))
            {
                emergencyHost.Kill(entireProcessTree: true);
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (!OwnedPtyWitness.Exited(emergencyHost)) await Task.Delay(20, cleanup.Token);
            }
        }
    }

    [Test]
    public async Task Dispose_with_kill_disabled_leaves_the_session_adoptable()
    {
        await OwnedPtyFixture.ScopeAsync(async fixture =>
        {
            fixture.Client.KillOnDispose = false;
            await fixture.Adapter.DisposeAsync();
            await fixture.Client.DisposeAsync();
            fixture.Witness.AssertAlive();
            await using var adopter = new DirectSessionRunnerClient(Path.Combine(fixture.Root, "logs"),
                ptyBackend: OperatingSystem.IsWindows() ? "modern" : null);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try
            {
                await adopter.AdoptOrphanedHostsAsync(deadline.Token);
                var adopted = await adopter.GetAsync(fixture.SessionId, deadline.Token);
                adopted.HostPid.ShouldBe(fixture.Witness.Entries.Single(x => x.Role == "host").Process.Id);
                await OwnedPtyFixture.AssertPromptAsync(adopter, fixture.SessionId, deadline.Token);
                await adopter.SimulateRunnerRestartAsync(deadline.Token);
                adopter.KillOnDispose.ShouldBeFalse("restart-preserves-optout");
                fixture.Witness.AssertAlive();
                await OwnedPtyFixture.AssertPromptAsync(adopter, fixture.SessionId, deadline.Token);
            }
            finally { adopter.KillOnDispose = true; await adopter.DisposeAsync(); }
            fixture.Witness.AssertExited();
            await fixture.DeleteRootAsync();
        });
    }

    [Test]
    public async Task Dispose_does_not_touch_another_clients_host()
    {
        await OwnedPtyFixture.ScopeAsync(async a =>
        await OwnedPtyFixture.ScopeAsync(async b =>
        {
            await a.Client.DisposeAsync();
            a.Witness.AssertExited();
            b.Witness.AssertAlive();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await OwnedPtyFixture.AssertPromptAsync(b.Client, b.SessionId, deadline.Token);
            await b.Client.DisposeAsync();
            b.Witness.AssertExited();
            await a.DeleteRootAsync();
            await b.DeleteRootAsync();
        }));
    }

    [Test]
    public async Task Dispose_is_idempotent()
    {
        await OwnedPtyFixture.ScopeAsync(async fixture =>
        {
            var calls = 0;
            fixture.Client.OnDisposeCore = () => calls++;
            var first = fixture.Client.DisposeAsync().AsTask();
            var second = fixture.Client.DisposeAsync().AsTask();
            Exception? failure = null;
            try { await Task.WhenAll(first, second); } catch (Exception ex) { failure = ex; }
            calls.ShouldBe(1, "dispose-core-once");
            ReferenceEquals(first, second).ShouldBeTrue("second call shares completion");
            failure.ShouldBeNull();
            fixture.Witness.AssertExited();
            await using var holder = Environment.GetEnvironmentVariable("C1515_HOLD_SHADOW_IMAGE") == "until-denial"
                ? await WorktreeLockChild.StartAsync("file", fixture.ConsoleImages.Single().Path) : null;
            if (holder is not null)
                fixture.Cleanup.DenialObserved = async () =>
                {
                    fixture.Cleanup.Diagnostic.ShouldContain($"pid={holder.ProcessId}");
                    fixture.Cleanup.Diagnostic.ShouldContain($"start={holder.StartTicks}");
                    holder.Exited.ShouldBeFalse();
                    await holder.ReleaseAsync();
                };
            await fixture.DeleteRootAsync();
        });
    }

    [Test]
    public async Task Body_failure_still_reaps_the_owned_host()
    {
        var fixture = await OwnedPtyFixture.StartAsync();
        var sentinel = new InvalidOperationException("C1020 body sentinel");
        Exception? caught = null;
        try
        {
            await TestOwnedPtyHost.ScopeAsync(
                async () => { await using (fixture.Client) { throw sentinel; } },
                () => TestOwnedPtyHost.ScopeAsync(
                    () => { fixture.Witness.AssertExited(); return Task.CompletedTask; },
                    () => fixture.DisposeAsync().AsTask()));
        }
        catch (Exception ex) { caught = ex; }
        ReferenceEquals(caught, sentinel).ShouldBeTrue("identical body sentinel");
        Directory.Exists(fixture.Root).ShouldBeFalse("private-tree-deletable after body failure");
    }
    [Test]
    public async Task Dispose_awaits_exit_of_its_running_host_and_descendants()
    {
        await OwnedPtyFixture.ScopeAsync(async fixture =>
        {
            var elapsed = Stopwatch.StartNew();
            await fixture.Client.DisposeAsync();
            fixture.Witness.AssertExited();
            elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(10), "cleanup-before-ttl");
            await fixture.DeleteRootAsync();
        });
    }
}

// These observer handles are separate from the cleanup implementation and survive manifest removal.
internal sealed class OwnedPtyWitness : IAsyncDisposable
{
    internal sealed record Entry(Process Process, DateTime Start, string Image, string Role, int Parent);
    internal readonly List<Entry> Entries = [];
    private string? _logPath;
    public static async Task<OwnedPtyWitness> CaptureAsync(string manifestDir, Guid sessionId, CancellationToken ct)
    {
        var witness = new OwnedPtyWitness();
        try
        {
            var manifest = PtyHostManifest.TryLoad(PtyHostManifest.PathFor(manifestDir, sessionId));
            manifest.ShouldNotBeNull("independent manifest witness");
            manifest.SessionId.ShouldBe(sessionId);
            var log = Path.Combine(Path.GetDirectoryName(manifestDir)!, "logs", sessionId.ToString("N") + ".log");
            witness._logPath = log;
            Console.WriteLine($"C1020 platform={System.Runtime.InteropServices.RuntimeInformation.OSDescription} session={sessionId:D} manifest={PtyHostManifest.PathFor(manifestDir, sessionId)} linger-hours=0.02 build={typeof(OwnedPtyWitness).Assembly.Location}");
            witness.Add(manifest.HostPid, "host", 0);
            manifest.ChildPid.ShouldNotBeNull("nonempty child witness");
            witness.Add(manifest.ChildPid.Value, "child", manifest.HostPid);
            if (OperatingSystem.IsWindows())
            {
                using var query = new ManagementObjectSearcher("SELECT ProcessId,ParentProcessId,Name FROM Win32_Process");
                using var rows = query.Get();
                var processes = rows.Cast<ManagementObject>().Select(x =>
                    (Pid: Convert.ToInt32(x["ProcessId"]), Parent: Convert.ToInt32(x["ParentProcessId"]), Name: (string)x["Name"])).ToArray();
                var parents = new HashSet<int> { manifest.HostPid };
                bool changed;
                do
                {
                    changed = false;
                    foreach (var row in processes.Where(x => parents.Contains(x.Parent)).ToArray())
                    {
                        if (!parents.Add(row.Pid)) continue;
                        changed = true;
                        if (witness.Entries.All(x => x.Process.Id != row.Pid))
                            witness.Add(row.Pid, row.Name.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase) ? "console" : "descendant", row.Parent);
                    }
                } while (changed);
                witness.Entries.ShouldContain(x => x.Role == "console", "nonempty Windows console witness");
                var host = witness.Entries.Single(x => x.Role == "host").Process;
                var conpty = host.Modules.Cast<ProcessModule>().Single(x =>
                    string.Equals(x.ModuleName, ConPtyRedistributable.DllName, StringComparison.OrdinalIgnoreCase)).FileName;
                ConPtyRedistributable.VerifyShippedHashes(conpty).Ok.ShouldBeTrue("modern-package-provenance");
                Console.WriteLine($"C1020 package={ConPtyRedistributable.PackageId} version={ConPtyRedistributable.PackageVersion}");
                var hostImage = witness.Entries.Single(x => x.Role == "host").Image;
                foreach (var binary in witness.Entries.Select(x => x.Image).Concat(new[]
                {
                    conpty, Path.Combine(Path.GetDirectoryName(hostImage)!, "Antiphon.PtyHost.dll"),
                    typeof(Antiphon.SessionRunner.SessionRunnerRuntime).Assembly.Location,
                    typeof(OwnedPtyWitness).Assembly.Location,
                }).Distinct())
                {
                    using var content = File.OpenRead(binary);
                    Console.WriteLine($"C1020 binary={binary} sha256={Convert.ToHexStringLower(SHA256.HashData(content))} version={FileVersionInfo.GetVersionInfo(binary).FileVersion}");
                }
                using var commandQuery = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId={manifest.HostPid}");
                using var commands = commandQuery.Get();
                var command = commands.Cast<ManagementObject>().Single()["CommandLine"]?.ToString();
                command.ShouldNotBeNull();
                command.ShouldContain("--linger-hours 0.02", customMessage: "actual-linger-argument");
                Console.WriteLine("C1020 host-command=" + command);
                (await LiveFixtureText.ReadAsync(log, cancellationToken: ct))
                    .ShouldContain("pty backend: ModernConPty (requested 'modern')");
            }
            TestOwnedPtyHost.ValidateWitnesses(witness.Entries.Select(x => (x.Role, !Exited(x.Process))), OperatingSystem.IsWindows());
            foreach (var entry in witness.Entries)
            {
                entry.Process.HasExited.ShouldBeFalse("alive-before: " + entry.Role);
                Console.WriteLine($"C1020 witness session={sessionId:D} role={entry.Role} pid={entry.Process.Id} start={entry.Start:O} parent={entry.Parent} image={entry.Image} alive=true at={DateTime.UtcNow:O}");
            }
            return witness;
        }
        catch { foreach (var entry in witness.Entries) entry.Process.Dispose(); throw; }
    }

    private void Add(int pid, string role, int parent)
    {
        var process = Process.GetProcessById(pid);
        try { Entries.Add(new(process, process.StartTime.ToUniversalTime(), process.MainModule!.FileName, role, parent)); }
        catch { process.Dispose(); throw; }
    }

    internal static bool Exited(Process process)
    {
        if (process.HasExited) return true;
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var stat = File.ReadAllText($"/proc/{process.Id}/stat");
            return stat[(stat.LastIndexOf(')') + 2)] is 'Z' or 'X';
        }
        catch (IOException ex) when (ex is not FileNotFoundException && ex.HResult == 3) { return true; } // ESRCH: reaped after open.
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    public void AssertAlive()
    {
        foreach (var entry in Entries)
            Exited(entry.Process).ShouldBeFalse("detach-" + entry.Role + "-alive");
    }

    public void AssertExited()
    {
        if (_logPath is not null && File.Exists(_logPath))
            Console.WriteLine("C1020 host-log-ending\n" + LiveFixtureText.ReadWithRetryAsync(_logPath).GetAwaiter().GetResult());
        foreach (var entry in Entries)
        {
            var exited = Exited(entry.Process);
            Console.WriteLine($"C1020 witness role={entry.Role} pid={entry.Process.Id} exited={exited} at={DateTime.UtcNow:O}");
            exited.ShouldBeTrue(entry.Role + "-exited-at-return");
        }
    }

    public void Release()
    {
        foreach (var entry in Entries) entry.Process.Dispose();
        Entries.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var entry in Entries)
            {
                if (Exited(entry.Process)) continue;
                using var current = Process.GetProcessById(entry.Process.Id);
                current.StartTime.ToUniversalTime().ShouldBe(entry.Start, "emergency generation must match");
                current.Kill(entireProcessTree: true);
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Entries.Any(x => !Exited(x.Process))) await Task.Delay(20, deadline.Token);
        }
        finally { Release(); }
    }
}

internal sealed class OwnedPtyFixture : IAsyncDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "c1020-pty-" + Guid.NewGuid().ToString("N"));
    public Guid SessionId { get; } = Guid.NewGuid();
    public DirectSessionRunnerClient Client { get; private set; } = null!;
    public RunnerGrokAdapter Adapter { get; private set; } = null!;
    public OwnedPtyWitness Witness { get; private set; } = null!;
    internal OwnedPtyFixtureCleanup.Image[] ConsoleImages { get; private set; } = [];
    internal OwnedPtyFixtureCleanup Cleanup { get; private set; } = null!;

    public static async Task<OwnedPtyFixture> StartAsync()
    {
        var fixture = new OwnedPtyFixture();
        fixture.Cleanup = new(fixture.Root, [], $"session={fixture.SessionId}; startup incomplete");
        var started = false;
        await TestOwnedPtyHost.ScopeAsync(async () =>
        {
            Directory.CreateDirectory(Path.Combine(fixture.Root, "cwd"));
            fixture.Client = new(Path.Combine(fixture.Root, "logs"), ptyBackend: OperatingSystem.IsWindows() ? "modern" : null);
            fixture.Adapter = CreateAdapter(fixture.Client);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await fixture.Adapter.StartAsync(new AgentLaunchSpec("fakegrok", AgentKind.Grok,
                TestAppHostPath.Require("fakegrok", AppContext.BaseDirectory),
                ["--session-id", fixture.SessionId.ToString("D"), "--cwd", Path.Combine(fixture.Root, "cwd")],
                new Dictionary<string, string>
                {
                    ["GROK_HOME"] = Path.Combine(fixture.Root, "grok-home"),
                    ["ANTIPHON_FAKE_GROK_LINUX_COMPOSER"] = "0",
                    ["ANTIPHON_FAKE_LF_ENTER"] = OperatingSystem.IsWindows() ? "0" : "1",
                }, Path.Combine(fixture.Root, "cwd"), 120, 30, SessionId: fixture.SessionId), deadline.Token);
            fixture.Witness = await OwnedPtyWitness.CaptureAsync(
                fixture.Client.PtyHostManifestDir, fixture.SessionId, deadline.Token);
            fixture.ConsoleImages = fixture.Witness.Entries.Where(x => x.Role == "console")
                .Select(x => new OwnedPtyFixtureCleanup.Image(x.Image, File.GetAttributes(x.Image))).ToArray();
            fixture.Cleanup = new(fixture.Root, fixture.ConsoleImages,
                string.Join("; ", fixture.Witness.Entries.Select(x => $"session={fixture.SessionId} pid={x.Process.Id} start={x.Start.Ticks} image={x.Image} role={x.Role}")));
            (await fixture.Adapter.WaitForReadyAsync(deadline.Token)).ShouldBeTrue();
            started = true;
        }, () => started ? Task.CompletedTask : fixture.DisposeAsync().AsTask());
        return fixture;
    }

    internal static async Task ScopeAsync(Func<OwnedPtyFixture, Task> body)
    {
        var fixture = await StartAsync();
        await TestOwnedPtyHost.ScopeAsync(() => body(fixture), () => fixture.DisposeAsync().AsTask());
    }

    internal static RunnerGrokAdapter CreateAdapter(DirectSessionRunnerClient client) => new(client,
        Options.Create(new AgentRegistrySettings { GrokReadyMaxWaitMs = 10000, GrokReadyQuietPeriodMs = 200, GrokReadyMinTotalWaitMs = 0 }),
        Options.Create(new SupervisionSettings { DeliveryVerification = new DeliveryVerificationSettings { Enabled = false } }));

    internal static async Task AssertPromptAsync(DirectSessionRunnerClient client, Guid session, CancellationToken ct)
    {
        await using var adapter = CreateAdapter(client);
        await adapter.AttachAsync(session, ct);
        (await adapter.WaitForReadyAsync(ct)).ShouldBeTrue("adopted recipient ready");
        var baseline = (await client.GetTranscriptAsync(session, ct)).LastSequence;
        var body = "C1020 HEAD " + Guid.NewGuid().ToString("N") + " TAIL";
        await adapter.SendPromptAsync(body, ct);
        SessionRunnerTranscriptDto transcript;
        do
        {
            transcript = await client.GetTranscriptAsync(session, ct);
            if (transcript.Entries.Any(x => x.Kind == TranscriptKinds.UserPrompt && x.Sequence > baseline)) break;
            await Task.Delay(25, ct);
        } while (true);
        var prompts = transcript.Entries.Where(x => x.Kind == TranscriptKinds.UserPrompt && x.Sequence > baseline).ToArray();
        prompts.ShouldHaveSingleItem();
        prompts[0].Text.ShouldBe(body, "complete unique UserPrompt after baseline");
    }
    public async Task DeleteRootAsync()
    {
        Witness?.Release();
        await Cleanup.DeleteAsync();
        Directory.Exists(Root).ShouldBeFalse("private-tree-deletable");
    }

    public async ValueTask DisposeAsync()
    {
        await TestOwnedPtyHost.ScopeAsync(
            () => Adapter is null ? Task.CompletedTask : Adapter.DisposeAsync().AsTask(),
            () => TestOwnedPtyHost.ScopeAsync(
                () => Client is null ? Task.CompletedTask : Client.DisposeAsync().AsTask(),
                () => TestOwnedPtyHost.ScopeAsync(
                    () => Witness is null ? Task.CompletedTask : Witness.DisposeAsync().AsTask(),
                    DeleteRootAsync)));
    }
}
