namespace Antiphon.Checkpoints;

// The process-start seam below ProcessDriver. ProcessDriver keeps the start info and environment policy and asks the
// factory for one handle per child. The real factory is SystemProcessHandleFactory: a kill-on-close job object on
// Windows (WindowsJobProcessHandle), proven membership elsewhere (UnixRowProcessHandle). A test passes its own factory
// to `new ProcessDriver(...)` and so starts no process.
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
        OperatingSystem.IsWindows() ? new WindowsJobProcessHandle(startInfo) : new UnixRowProcessHandle(startInfo);
}
