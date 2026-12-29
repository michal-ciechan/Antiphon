using Antiphon.Tests.TestHelpers;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using Antiphon.TestSupport;

namespace Antiphon.Tests.Scripts;

internal sealed record LinuxOwnerFaults(
    string? HelperMode = null,
    Func<int, LinuxScriptHarnessProcess.LinuxIdentity>? IdentityReader = null,
    Func<Stream, string, CancellationToken, Task>? StopWriter = null);

internal sealed class LinuxScriptHarnessProcess : IOwnedScriptProcess
{
    private readonly ScriptProcessRequest _request;
    private readonly Socket _listener;
    private readonly Process _supervisor;
    private readonly string _nonce = Guid.NewGuid().ToString("N");
    private NetworkStream? _control;
    private Socket? _socket;
    private int _pgid;
    private int _sid;
    private long _supervisorStart;
    private int _rootPid;
    private long _rootStart;
    private bool _terminated;
    private readonly LinuxOwnerFaults? _faults;

    public StreamReader Stdout => _supervisor.StandardOutput;
    public StreamReader Stderr => _supervisor.StandardError;
    internal int SupervisorId => _supervisor.Id;
    internal int ConfirmedGroupId => _pgid;
    internal bool SupervisorHasExited => _supervisor.HasExited;
    internal StreamWriter RootStdin => _supervisor.StandardInput;
    internal void DisconnectControl() { _control?.Dispose(); _socket?.Dispose(); }
    internal Task SendStopForTestAsync(CancellationToken token) =>
        WriteFrameAsync(_control ?? throw new InvalidOperationException("Control is not connected."), "STOP " + _nonce, token);

    internal LinuxScriptHarnessProcess(ScriptProcessRequest request, LinuxOwnerFaults? faults = null)
    {
        _request = request;
        _faults = faults;
        var helper = TestHelperOutput.PathOf("Antiphon.ScriptHarnessHost");
        if (!File.Exists(helper)) throw new FileNotFoundException("ScriptHarness Linux owner helper was not staged.", helper);
        Directory.CreateDirectory(request.ControlDirectory);
        var socketPath = Path.Combine(request.ControlDirectory, "owner.sock");
        _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            _listener.Bind(new UnixDomainSocketEndPoint(socketPath));
            _listener.Listen(1);
            var start = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
                UseShellExecute = false, WorkingDirectory = Directory.GetCurrentDirectory()
            };
            foreach (var arg in new[] { helper, "linux-owner", socketPath, _nonce, request.Executable,
                         request.Script, request.CaseName, request.ResultsDirectory,
                         ((long)(request.ExecutionBudget + request.CleanupBudget).TotalMilliseconds).ToString(CultureInfo.InvariantCulture),
                         faults?.HelperMode ?? "v1" })
                start.ArgumentList.Add(arg);
            if (request.AdditionalArguments is not null)
                foreach (var arg in request.AdditionalArguments) start.ArgumentList.Add(arg);
            _supervisor = Process.Start(start) ?? throw new InvalidOperationException("Linux ScriptHarness owner did not start.");
            if (!request.KeepStdinOpen) _supervisor.StandardInput.Close();
        }
        catch
        {
            _listener.Dispose();
            ReadOnlyDirectory.Delete(request.ControlDirectory);
            throw;
        }
    }

    public async Task<int> StartAndWaitForRootAsync(CancellationToken cancellationToken)
    {
        var accept = _listener.AcceptAsync(cancellationToken).AsTask();
        var exited = _supervisor.WaitForExitAsync(cancellationToken);
        if (await Task.WhenAny(accept, exited) == exited && !accept.IsCompletedSuccessfully)
        {
            var cause = _supervisor.ExitCode == 3 ? "setsid failure" : "helper launch failure";
            throw new IOException($"Linux ScriptHarness supervisor exited before handshake (exit {_supervisor.ExitCode}): {cause}.");
        }
        _socket = await accept;
        _control = new NetworkStream(_socket, ownsSocket: false);
        var hello = await ReadFrameAsync(_control, cancellationToken);
        var identity = ValidateHello(hello, _nonce, _supervisor.Id,
            ReadIdentity(Environment.ProcessId).Group, _faults?.IdentityReader ?? ReadIdentity);
        _pgid = identity.Group;
        _sid = identity.Session;
        _supervisorStart = identity.Start;
        await WriteFrameAsync(_control, "START " + _nonce, cancellationToken);
        var rootFrame = (await ReadFrameAsync(_control, cancellationToken)).Split(' ');
        if (rootFrame.Length != 4 || rootFrame[0] != "ROOT" || rootFrame[1] != _nonce ||
            !int.TryParse(rootFrame[2], out _rootPid) || !long.TryParse(rootFrame[3], out _rootStart) ||
            _rootPid <= 1 || _rootStart <= 0)
            throw new InvalidDataException("Linux ScriptHarness root identity was not reported.");
        return ValidateRootExit(await ReadFrameAsync(_control, cancellationToken), _nonce, _rootPid, _rootStart);
    }

    public async Task TerminateAsync(CancellationToken cancellationToken)
    {
        if (_terminated) return;
        _terminated = true;
        _supervisor.Refresh();
        var observed = _faults?.IdentityReader?.Invoke(_supervisor.Id);
        var mismatch = observed is not null && observed.Value.Start != _supervisorStart;
        if (_supervisor.HasExited || mismatch)
        {
            throw new IOException($"Linux ScriptHarness supervisor exited before explicit stop;" +
                (mismatch ? " identity mismatch;" : "") + " group custody is unknown.");
        }
        if (_control is null)
        {
            // Before a valid handshake, disconnect is the supervisor's safe stop path.
            _listener.Dispose();
            return;
        }
        if (_faults?.StopWriter is { } writer)
            await writer(_control, "STOP " + _nonce, cancellationToken);
        else
            await WriteFrameAsync(_control, "STOP " + _nonce, cancellationToken);
    }

    public async Task ConfirmDeadAsync(CancellationToken cancellationToken)
    {
        await _supervisor.WaitForExitAsync(cancellationToken);
        if (_pgid == 0) return;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var executing = new List<int>();
            foreach (var path in Directory.EnumerateDirectories("/proc"))
            {
                if (!int.TryParse(Path.GetFileName(path), out var pid)) continue;
                if (!TryReadProcIdentity(pid, _faults?.IdentityReader ?? ReadIdentity, out var identity)) continue;
                if (identity.Group == _pgid && identity.Session == _sid && IsExecutingState(identity.State))
                    executing.Add(pid);
            }
            if (executing.Count == 0) return;
            try { await Task.Delay(20, cancellationToken); }
            catch (OperationCanceledException ex)
            {
                throw new IOException("Linux ScriptHarness group still has executing members at cleanup deadline: " +
                    string.Join(",", executing), ex);
            }
        }
    }

    public void CloseStreams()
    {
        _supervisor.StandardOutput.Dispose();
        _supervisor.StandardError.Dispose();
        _supervisor.StandardInput.Dispose();
        _control?.Dispose();
        _socket?.Dispose();
    }

    public string DescribePipeHolders()
    {
        try
        {
            var targets = new HashSet<string>(StringComparer.Ordinal);
            CollectPipeTarget(Stdout.BaseStream, targets);
            CollectPipeTarget(Stderr.BaseStream, targets);
            if (targets.Count == 0) return "unidentified";
            var self = Environment.ProcessId;
            var names = new List<string>(8);
            foreach (var entry in Directory.EnumerateDirectories("/proc"))
            {
                if (names.Count == 8) break;
                if (!int.TryParse(Path.GetFileName(entry), NumberStyles.None, CultureInfo.InvariantCulture, out var pid) ||
                    pid <= 0 || pid == self)
                    continue;
                if (!HoldsPipe(pid, targets)) continue;
                names.Add(pid.ToString(CultureInfo.InvariantCulture) + ":" + ReadComm(pid));
            }
            return names.Count == 0 ? "unidentified" : string.Join(",", names);
        }
        catch
        {
            return "unidentified";
        }
    }

    private static void CollectPipeTarget(Stream stream, HashSet<string> targets)
    {
        SafeHandle? handle = stream switch
        {
            FileStream file when !file.SafeFileHandle.IsInvalid && !file.SafeFileHandle.IsClosed => file.SafeFileHandle,
            PipeStream pipe when !pipe.SafePipeHandle.IsInvalid && !pipe.SafePipeHandle.IsClosed => pipe.SafePipeHandle,
            _ => null
        };
        if (handle is null) return;
        var fd = (int)handle.DangerousGetHandle();
        if (fd < 0) return;
        var target = ReadLinkOrNull("/proc/self/fd/" + fd.ToString(CultureInfo.InvariantCulture));
        if (target is not null && target.StartsWith("pipe:[", StringComparison.Ordinal))
            targets.Add(target);
    }

    private static bool HoldsPipe(int pid, HashSet<string> targets)
    {
        try
        {
            var fdDirectory = "/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/fd";
            foreach (var fd in Directory.EnumerateFileSystemEntries(fdDirectory))
            {
                var target = ReadLinkOrNull(fd);
                if (target is not null && targets.Contains(target)) return true;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return false;
    }

    private static string ReadComm(int pid)
    {
        try
        {
            var comm = File.ReadAllText("/proc/" + pid.ToString(CultureInfo.InvariantCulture) + "/comm").Trim();
            return comm.Length == 0 ? "unknown" : comm;
        }
        catch (IOException) { return "unknown"; }
        catch (UnauthorizedAccessException) { return "unknown"; }
    }

    private static string? ReadLinkOrNull(string path)
    {
        var buffer = new byte[4096];
        var written = (int)ReadLink(path, buffer, buffer.Length);
        if (written <= 0 || written >= buffer.Length) return null;
        return Encoding.UTF8.GetString(buffer, 0, written);
    }

    [DllImport("libc", EntryPoint = "readlink", SetLastError = true)]
    private static extern nint ReadLink(string path, byte[] buffer, nint size);

    public void Dispose()
    {
        _control?.Dispose();
        _socket?.Dispose();
        _listener.Dispose();
        _supervisor.Dispose();
    }

    internal static bool IsExecutingState(char state) => state is not ('Z' or 'X');

    internal static LinuxIdentity ValidateHello(string frame, string nonce, int supervisorPid, int callerGroup,
        Func<int, LinuxIdentity> readIdentity)
    {
        var hello = frame.Split(' ');
        if (hello.Length != 6 || hello[0] != "HELLO" || hello[1] != nonce ||
            !int.TryParse(hello[2], out var pid) || !long.TryParse(hello[3], out var start) ||
            !int.TryParse(hello[4], out var pgid) || !int.TryParse(hello[5], out var sid))
            throw new InvalidDataException("Invalid Linux ScriptHarness ownership handshake.");
        var observed = readIdentity(pid);
        if (pid != supervisorPid || pid <= 1 || pgid <= 1 || pid != pgid || pid != sid ||
            pgid == callerGroup || observed.Start != start || observed.Group != pgid || observed.Session != sid)
            throw new InvalidDataException("Linux ScriptHarness owner identity does not match private session.");
        return observed;
    }

    internal static int ValidateRootExit(string frame, string nonce, int rootPid, long rootStart)
    {
        var exitFrame = frame.Split(' ');
        if (exitFrame.Length != 5 || exitFrame[0] != "EXIT" || exitFrame[1] != nonce ||
            !int.TryParse(exitFrame[2], out var exitPid) || !long.TryParse(exitFrame[3], out var exitStart) ||
            !int.TryParse(exitFrame[4], out var exitCode) || exitPid != rootPid || exitStart != rootStart)
            throw new InvalidDataException("Linux ScriptHarness root exit receipt did not match root identity.");
        return exitCode;
    }

    internal static bool IsVanishedProc(Exception exception)
    {
        if (exception is FileNotFoundException or DirectoryNotFoundException) return true;
        // A vanished /proc entry is IOException 0x80070003 (Win32 path-not-found, low word 3)
        // on this runtime. Match that code, not the locale-specific message.
        return exception is IOException io && (io.HResult & 0xFFFF) is 2 or 3;
    }

    internal static bool TryReadProcIdentity(int pid, Func<int, LinuxIdentity> read, out LinuxIdentity identity)
    {
        try
        {
            identity = read(pid);
            return true;
        }
        catch (Exception exception) when (IsVanishedProc(exception))
        {
            identity = default;
            return false;
        }
    }

    internal static LinuxIdentity ReadIdentity(int pid)
    {
        var stat = File.ReadAllText($"/proc/{pid}/stat");
        var end = stat.LastIndexOf(") ", StringComparison.Ordinal);
        if (end < 0) throw new InvalidDataException("Malformed /proc identity.");
        var fields = stat[(end + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new LinuxIdentity(fields[0][0], int.Parse(fields[2], CultureInfo.InvariantCulture),
            int.Parse(fields[3], CultureInfo.InvariantCulture), long.Parse(fields[19], CultureInfo.InvariantCulture));
    }

    internal readonly record struct LinuxIdentity(char State, int Group, int Session, long Start);

    internal static async Task<string> ReadFrameAsync(Stream stream, CancellationToken token)
    {
        using var bytes = new MemoryStream();
        var one = new byte[1];
        while (bytes.Length <= 4096)
        {
            if (await stream.ReadAsync(one, token) == 0) throw new EndOfStreamException("ScriptHarness control disconnected.");
            if (one[0] == (byte)'\n') return Encoding.UTF8.GetString(bytes.ToArray());
            bytes.WriteByte(one[0]);
        }
        throw new InvalidDataException("ScriptHarness control frame exceeds 4096 bytes.");
    }

    private static Task WriteFrameAsync(Stream stream, string message, CancellationToken token) =>
        stream.WriteAsync(Encoding.UTF8.GetBytes(message + "\n"), token).AsTask();
}
