using System.Runtime.InteropServices;

namespace Antiphon.FakeCodex;

/// <summary>
/// Raw console input, as fakegrok and fakeclaude set it: on Windows no line input, echo or processed input and VT input
/// on, UTF-8 code pages; on a Linux tty no canonical mode, echo, signals or CR/LF translation, read with libc so a CR
/// arrives as its own byte (Console.OpenStandardInput on a Linux tty is line-buffered).
/// </summary>
internal static class ConsoleIo
{
    private const int STD_INPUT_HANDLE = -10;
    private const int STD_OUTPUT_HANDLE = -11;
    private const uint ENABLE_PROCESSED_INPUT = 0x0001;
    private const uint ENABLE_LINE_INPUT = 0x0002;
    private const uint ENABLE_ECHO_INPUT = 0x0004;
    private const uint ENABLE_VIRTUAL_TERMINAL_INPUT = 0x0200;
    private const uint ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x0004;

    public static void EnableRaw()
    {
        if (OperatingSystem.IsLinux())
        {
            EnableLinuxRaw();
            return;
        }
        if (!OperatingSystem.IsWindows())
            return;
        try
        {
            SetConsoleOutputCP(65001);
            SetConsoleCP(65001);
            var stdIn = GetStdHandle(STD_INPUT_HANDLE);
            if (GetConsoleMode(stdIn, out var inMode))
            {
                inMode &= ~(ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT | ENABLE_PROCESSED_INPUT);
                inMode |= ENABLE_VIRTUAL_TERMINAL_INPUT;
                SetConsoleMode(stdIn, inMode);
            }
            var stdOut = GetStdHandle(STD_OUTPUT_HANDLE);
            if (GetConsoleMode(stdOut, out var outMode))
                SetConsoleMode(stdOut, outMode | ENABLE_VIRTUAL_TERMINAL_PROCESSING);
        }
        catch
        {
            // Best effort: under ConPTY the defaults are workable.
        }
    }

    public static int ReadStdin(Stream? consoleStdin, byte[] buf)
    {
        if (!OperatingSystem.IsLinux())
            return consoleStdin!.Read(buf, 0, buf.Length);
        while (true)
        {
            var n = LinuxRead(0, buf, buf.Length);
            if (n >= 0)
                return n;
            if (Marshal.GetLastPInvokeError() != 4) // EINTR retries; anything else is EOF
                return 0;
        }
    }

    private static void EnableLinuxRaw()
    {
        try
        {
            if (IsAtty(0) != 1)
                return;
            var termios = new byte[60];
            if (TcGetAttr(0, termios) != 0)
                return;
            var input = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(termios.AsSpan(0));
            var local = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(termios.AsSpan(12));
            const uint inlcr = 0x40, igncr = 0x80, icrnl = 0x100;
            const uint isig = 0x1, icanon = 0x2, echo = 0x8, echoe = 0x10, echok = 0x20, echonl = 0x40, iexten = 0x8000;
            input &= ~(inlcr | igncr | icrnl);
            local &= ~(isig | icanon | echo | echoe | echok | echonl | iexten);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(termios.AsSpan(0), input);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(termios.AsSpan(12), local);
            termios[22] = 0; // VTIME
            termios[23] = 1; // VMIN
            TcSetAttr(0, 0, termios);
        }
        catch
        {
            // A non-tty stdin keeps the caller's mode.
        }
    }

    [DllImport("libc", EntryPoint = "read", SetLastError = true)]
    private static extern int LinuxRead(int fd, byte[] buffer, int count);

    [DllImport("libc", EntryPoint = "isatty")]
    private static extern int IsAtty(int fd);

    [DllImport("libc", EntryPoint = "tcgetattr", SetLastError = true)]
    private static extern int TcGetAttr(int fd, byte[] termios);

    [DllImport("libc", EntryPoint = "tcsetattr", SetLastError = true)]
    private static extern int TcSetAttr(int fd, int actions, byte[] termios);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleOutputCP(uint wCodePageID);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCP(uint wCodePageID);
}
