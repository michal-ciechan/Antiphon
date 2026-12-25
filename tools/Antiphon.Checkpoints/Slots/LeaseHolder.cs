namespace Antiphon.Checkpoints;

/// <summary>
/// One live process whose pid the build-slot broker treats as the lease holder.
/// A pid-idempotent broker returns the same lease for the same pid, so each
/// in-flight driver needs its own holder.
/// </summary>
public interface ILeaseHolder : IAsyncDisposable
{
    int Pid { get; }

    string? ProcessStartUtc { get; }
}

public interface ILeaseHolderSource
{
    ILeaseHolder Open();
}

public sealed class ProcessLeaseHolderSource : ILeaseHolderSource
{
    private readonly Func<Process, DateTime>? _startTimeReader;

    public ProcessLeaseHolderSource(Func<Process, DateTime>? startTimeReader = null) => _startTimeReader = startTimeReader;

    public ILeaseHolder Open() => ProcessLeaseHolder.Start(Environment.ProcessId, _startTimeReader);
}

public sealed class ProcessLeaseHolder : ILeaseHolder
{
    private readonly Process _process;
    private readonly string _processStartUtc;

    private ProcessLeaseHolder(Process process, string processStartUtc)
    {
        _process = process;
        _processStartUtc = processStartUtc;
    }

    public int Pid => _process.Id;

    public string? ProcessStartUtc => _processStartUtc;

    public static ProcessLeaseHolder Start(int parentPid, Func<Process, DateTime>? startTimeReader = null)
    {
        var dll = Path.Combine(AppContext.BaseDirectory, "Antiphon.Checkpoints.dll");
        var process = OperatingSystem.IsWindows() ? StartWindows(dll, parentPid) : StartRedirected(dll, parentPid);
        try
        {
            var started = (startTimeReader ?? (child => child.StartTime))(process);
            var startUtc = started.ToUniversalTime().ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            return new ProcessLeaseHolder(process, startUtc);
        }
        catch
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
                process.WaitForExit(2000);
            }
            finally
            {
                process.Dispose();
            }
            throw;
        }
    }

    // The holder reads nothing and writes nothing. On Windows it starts with no console at all: a console of its own
    // (CreateNoWindow) costs a conhost.exe per holder, and sharing this process's console would deliver a console
    // Ctrl+C to the holder, which has no handler and would exit, releasing the slot while the build it covers may
    // still be stopping. It inherits no handles, so it cannot keep another child's output pipe open either.
    // The host is this process's own dotnet.exe when it runs under one (the tool as `dotnet Antiphon.Checkpoints.dll`),
    // so nothing is searched for; else "dotnet" is found as before (CreateProcess's search, as Process.Start's). The
    // holder runs in the tool's own folder, not the caller's working directory.
    private static Process StartWindows(string dll, int parentPid) =>
        DetachedLauncher.StartRetained(new LaunchRequest(HostDotnet(Environment.ProcessPath),
            [dll, "hold", "--parent", parentPid.ToString(System.Globalization.CultureInfo.InvariantCulture)],
            AppContext.BaseDirectory));

    internal static string HostDotnet(string? processPath) =>
        processPath is { Length: > 0 } path && Path.IsPathFullyQualified(path)
            && string.Equals(Path.GetFileName(path), "dotnet.exe", StringComparison.OrdinalIgnoreCase)
            ? path : "dotnet";

    private static Process StartRedirected(string dll, int parentPid)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.ArgumentList.Add(dll);
        psi.ArgumentList.Add("hold");
        psi.ArgumentList.Add("--parent");
        psi.ArgumentList.Add(parentPid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Process.Start(psi) ?? throw new InvalidOperationException("slot holder did not start");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }

        try
        {
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException)
        {
        }

        _process.Dispose();
    }
}
