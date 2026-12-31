using System.IO.Pipes;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

/// <summary>
/// Linux 4.15 predates pidfd. F_SETOWN takes a kernel reference to a process on a private pipe.
/// Bind before checking the generation, then send only for a verified stop. The reference cannot
/// follow a recycled PID. Used by adoption and isolated runner recovery.
/// </summary>
public sealed class LinuxProcessSignal : IDisposable
{
    private const int SetOwner = 8, SetSignal = 10, SetFlags = 4, AsyncNotification = 0x2000;
    internal const int SigKill = 9;
    private readonly AnonymousPipeServerStream _pipe = new(PipeDirection.Out);

    private LinuxProcessSignal() { }

    public static LinuxProcessSignal? Bind(int pid)
    {
        if (pid <= 0) return null;
        var signal = new LinuxProcessSignal();
        if (Fcntl(signal._pipe.ClientSafePipeHandle, SetOwner, pid) == 0) return signal;
        signal.Dispose();
        return null;
    }

    public bool Send() => Send(SigKill);

    internal bool Terminate() => Send(15); // SIGTERM

    private bool Send(int signal)
    {
        var reader = _pipe.ClientSafePipeHandle;
        if (Fcntl(reader, SetSignal, signal) != 0 || Fcntl(reader, SetFlags, AsyncNotification) != 0)
            return false;
        _pipe.WriteByte(1);
        return true;
    }

    public void Dispose() => _pipe.Dispose();

    [DllImport("libc", EntryPoint = "fcntl")]
    private static extern int Fcntl(SafePipeHandle fd, int command, int value);
}
