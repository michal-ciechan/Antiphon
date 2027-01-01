using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Antiphon.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.TestSupport;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

/// <summary>
/// CARD-2914. A <c>dotnet-diagnostic-{pid}-{start}-socket</c> leaf is removed only when the named
/// process is gone, this namespace has no listener, the runner owns it, it is old enough, and the
/// holder scan is empty. Anything uncertain stays. The fixture root is a private directory, never /tmp.
/// </summary>
[Category("Integration")]
[ParallelLimiter<ProcessSpawnLimit>]
[Timeout(60_000)]
[NativeLinuxOnly("CARD-2914 Linux-only by construction: dotnet-diagnostic socket removal is a Linux lstat, pid and listener check")]
public sealed class C2914DiagnosticSocketSweepTests
{
    [Test]
    public async Task Dead_unheld_socket_is_removed(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(49));
        var response = await Run(root.Dir, execute: true, ct);
        var candidate = C1677TempSweepTests.Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.Removed, candidate.Detail);
        candidate.Family.ShouldBe(RunnerTempSweep.DiagnosticSocket);
        Present(path).ShouldBeFalse();
        response.Removed.ShouldBe(1);
    }

    [Test]
    public async Task Dead_unheld_socket_dry_run_leaves_the_file(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(49));
        var response = await Run(root.Dir, execute: false, ct);
        var candidate = C1677TempSweepTests.Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.WouldRemove, candidate.Detail);
        Present(path).ShouldBeTrue();
        response.Removed.ShouldBe(1);
    }

    [Test]
    public async Task Live_process_socket_is_kept(CancellationToken ct)
    {
        using var root = new Root();
        LinuxProcessIdentity.TryParseStartTicks(File.ReadAllText("/proc/self/stat"), out var ticks).ShouldBeTrue();
        var name = Name(Environment.ProcessId, ticks);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(49));
        var response = await Run(root.Dir, execute: true, ct);
        Kept(response, name, TempSweepCodes.LiveProcess, path);
    }

    [Test]
    public async Task Reused_pid_socket_is_removed(CancellationToken ct)
    {
        using var root = new Root();
        LinuxProcessIdentity.TryParseStartTicks(File.ReadAllText("/proc/self/stat"), out var ticks).ShouldBeTrue();
        var name = Name(Environment.ProcessId, ticks + 1);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(49));
        var response = await Run(root.Dir, execute: true, ct);
        C1677TempSweepTests.Single(response, name).Verdict.ShouldBe(TempSweepCodes.Removed);
        Present(path).ShouldBeFalse();
    }

    [Test]
    public async Task Listening_socket_is_kept_when_the_pid_is_dead(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var (path, held) = root.Socket(name, TimeSpan.FromHours(49), listen: true);
        using (held)
        {
            var response = await Run(root.Dir, execute: true, ct);
            Kept(response, name, TempSweepCodes.LiveProcess, path);
        }
    }

    [Test]
    public async Task Unknown_process_socket_is_kept(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(49));
        var response = await Run(root.Dir, execute: true, ct, process: (_, _) => LinuxChildState.Unknown);
        Kept(response, name, TempSweepCodes.UnprovenContent, path);
    }

    [Test]
    public async Task Unreadable_listener_table_keeps_the_socket(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(49));
        var response = await Run(root.Dir, execute: true, ct, listener: _ => null);
        Kept(response, name, TempSweepCodes.UnprovenContent, path);
    }

    [Test]
    public async Task Foreign_owner_socket_is_kept(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(49));
        var response = await Run(root.Dir, execute: true, ct, owner: _ => C1677TempSweepTests.Uid + 1);
        Kept(response, name, TempSweepCodes.ForeignOwner, path);
    }

    [Test]
    public async Task Young_socket_is_kept(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(1));
        var response = await Run(root.Dir, execute: true, ct);
        Kept(response, name, TempSweepCodes.TooYoung, path);
    }

    [Test]
    public async Task Held_socket_is_kept(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var (path, _) = root.Socket(name, TimeSpan.FromHours(49));
        var holders = new FakeHolderScan
        {
            Next = _ => new HolderScan(true, [new WorkspaceSlotHolder(4242, "/usr/bin/sleep", "cwd")]),
        };
        var response = await Run(root.Dir, execute: true, ct, holders: holders);
        Kept(response, name, TempSweepCodes.LiveProcess, path);
    }

    [Test]
    public async Task Directory_with_a_socket_name_is_kept(CancellationToken ct)
    {
        using var root = new Root();
        var name = Name(DeadPid(), 1);
        var path = root.Dir + "/" + name;
        Directory.CreateDirectory(path);
        Directory.SetLastWriteTimeUtc(path, C1677TempSweepTests.Now.UtcDateTime.AddHours(-49));
        var response = await Run(root.Dir, execute: true, ct);
        var candidate = C1677TempSweepTests.Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.Kept);
        candidate.Reason.ShouldBe(TempSweepCodes.UnprovenContent);
        Directory.Exists(path).ShouldBeTrue();
    }

    [Test]
    public async Task Names_outside_the_socket_pattern_stay_denied(CancellationToken ct)
    {
        using var root = new Root();
        string[] names =
        [
            "dotnet-diagnostic-nope", "dotnet-diagnostic-0-1-socket", "dotnet-diagnostic-1-socket",
            "dotnet-diagnostic-9999999999-1-socket", "dotnet-diagnostic-1-99999999999999999999-socket",
            "clr-debug-pipe-1-2-in",
        ];
        foreach (var name in names)
        {
            var path = root.Dir + "/" + name;
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, C1677TempSweepTests.Now.UtcDateTime.AddHours(-500));
        }
        var response = await Run(root.Dir, execute: true, ct, families: [new TempFamily("broad", "^.*$", null, null, "x")]);
        foreach (var name in names)
        {
            var candidate = C1677TempSweepTests.Single(response, name);
            candidate.Verdict.ShouldBe(TempSweepCodes.Kept);
            candidate.Reason.ShouldBe(TempSweepCodes.Denied);
            File.Exists(root.Dir + "/" + name).ShouldBeTrue();
        }
    }

    private static void Kept(PhoneHomeTempSweepResponse response, string name, string reason, string path)
    {
        var candidate = C1677TempSweepTests.Single(response, name);
        candidate.Verdict.ShouldBe(TempSweepCodes.Kept);
        candidate.Reason.ShouldBe(reason, candidate.Detail);
        Present(path).ShouldBeTrue();
        response.Removed.ShouldBe(0);
    }

    private static Task<PhoneHomeTempSweepResponse> Run(string dir, bool execute, CancellationToken ct,
        FakeHolderScan? holders = null, Func<string, int?>? owner = null, IReadOnlyList<TempFamily>? families = null,
        Func<int, long, LinuxChildState>? process = null, Func<string, bool?>? listener = null)
    {
        var sweep = new RunnerTempSweep(dir, families ?? RunnerTempSweep.RegisteredFamilies, holders ?? new FakeHolderScan(),
            path => (owner ?? (_ => C1677TempSweepTests.Uid))(path.Replace('\\', '/')), C1677TempSweepTests.Uid,
            new FakeTimeProvider(C1677TempSweepTests.Now), new TempSweepLimits(), _ => false)
        {
            DiagnosticProcess = process,
            DiagnosticListener = listener,
        };
        return sweep.SweepAsync(C1677TempSweepTests.Request(execute), ct);
    }

    private static int DeadPid()
    {
        var text = File.ReadAllText("/proc/sys/kernel/pid_max").Trim();
        return int.TryParse(text, out var max) && max > 1 ? max : 2_147_483_647;
    }

    private static string Name(int pid, long start) => FormattableString.Invariant($"dotnet-diagnostic-{pid}-{start}-socket");

    private static bool Present(string path)
    {
        try
        {
            _ = File.GetAttributes(path);
            return true;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    private sealed class Root : IDisposable
    {
        public string Dir { get; } = "/var/tmp/c2914-" + Guid.NewGuid().ToString("N");

        public Root()
        {
            var full = Path.GetFullPath(Dir);
            if (full == "/tmp" || full.StartsWith("/tmp/", StringComparison.Ordinal))
                throw new InvalidOperationException("socket fixture must not use the real /tmp");
            Directory.CreateDirectory(Dir);
        }

        public (string Path, Socket? Held) Socket(string name, TimeSpan age, bool listen = false)
        {
            var path = Dir + "/" + name;
            if (path.Length >= 108)
                throw new InvalidOperationException("unix socket path is at least 108 bytes");
            Socket? held = null;
            if (listen)
            {
                // Dispose unlinks the name. Hold the socket so the file and its /proc/net/unix row both stay.
                held = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                held.Bind(new UnixDomainSocketEndPoint(path));
            }
            else
                LeaveClosedSocket(path);
            File.SetLastWriteTimeUtc(path, C1677TempSweepTests.Now.UtcDateTime - age);
            return (path, held);
        }

        // A Socket.Dispose unlinks the bound name. libc close does not, and it drops the listener row.
        private static void LeaveClosedSocket(string path)
        {
            var fd = socket(1, 1, 0);
            if (fd < 0)
                throw new IOException("socket errno " + Marshal.GetLastPInvokeError());
            var bytes = Encoding.UTF8.GetBytes(path);
            var addr = new byte[2 + bytes.Length + 1];
            addr[0] = 1;
            Buffer.BlockCopy(bytes, 0, addr, 2, bytes.Length);
            try
            {
                if (bind(fd, addr, addr.Length) != 0)
                    throw new IOException("bind errno " + Marshal.GetLastPInvokeError());
            }
            finally
            {
                _ = close(fd);
            }
        }

        [DllImport("libc", SetLastError = true)]
        private static extern int socket(int domain, int type, int protocol);

        [DllImport("libc", SetLastError = true)]
        private static extern int bind(int fd, byte[] address, int length);

        [DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);

        public void Dispose()
        {
            try { Directory.Delete(Dir, recursive: true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
