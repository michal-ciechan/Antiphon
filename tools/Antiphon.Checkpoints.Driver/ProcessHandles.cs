namespace Antiphon.Checkpoints;

// The process-start seam below ProcessDriver. ProcessDriver keeps the confinement (BuildConfinement Prepare and
// Settle, the ledger the scheduler checks, the start info and environment policy) and asks the factory for one
// handle per child. The real factory is SystemProcessHandleFactory: a kill-on-close job object on Windows
// (WindowsJobProcessHandle), a plain Process elsewhere. A test passes its own factory to `new ProcessDriver(...)`
// and so keeps every confinement check while starting no process.
public interface IProcessHandle : IDisposable
{
    bool Start();
    void BeginRead(Action<string?> stdout, Action<string?> stderr);
    Task WaitForExitAsync(CancellationToken cancellationToken);
    bool HasExited { get; }
    int ExitCode { get; }
    void Kill(bool entireProcessTree);
}

public interface IProcessHandleFactory
{
    IProcessHandle Create(ProcessStartInfo startInfo);
}

internal sealed class SystemProcessHandleFactory : IProcessHandleFactory
{
    public IProcessHandle Create(ProcessStartInfo startInfo) =>
        OperatingSystem.IsWindows() ? new WindowsJobProcessHandle(startInfo) : new SystemProcessHandle(startInfo);

    private sealed class SystemProcessHandle : IProcessHandle
    {
        private readonly Process _process;
        public SystemProcessHandle(ProcessStartInfo startInfo) =>
            _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        public bool Start() => _process.Start();
        public void BeginRead(Action<string?> stdout, Action<string?> stderr)
        {
            _process.OutputDataReceived += (_, e) => stdout(e.Data);
            _process.ErrorDataReceived += (_, e) => stderr(e.Data);
            _process.BeginOutputReadLine();
            _process.BeginErrorReadLine();
        }
        public Task WaitForExitAsync(CancellationToken token) => _process.WaitForExitAsync(token);
        public bool HasExited => _process.HasExited;
        public int ExitCode => _process.ExitCode;
        public void Kill(bool entireProcessTree)
        {
            try
            {
                if (!_process.HasExited)
                    _process.Kill(entireProcessTree);
            }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }
        public void Dispose() => _process.Dispose();
    }
}
