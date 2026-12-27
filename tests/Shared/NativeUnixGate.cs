namespace Antiphon.TestSupport;

// Unix pty argv admission runs on Linux and macOS. NativeLinuxGate skips every host that is
// not Linux, which would also skip macOS, so this gate skips only Windows.
internal static class NativeUnixGate
{
    internal static void Require()
    {
        if (OperatingSystem.IsWindows())
            throw new TUnit.Core.Exceptions.SkipTestException("Unix checkpoint selected on Windows");
    }
}
