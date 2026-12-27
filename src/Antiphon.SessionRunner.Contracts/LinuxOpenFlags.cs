using System.Runtime.InteropServices;

namespace Antiphon.SessionRunner.Contracts;

// arm64 Linux gives these two open(2) flags other values than x64. The x64 values mean O_DIRECT and
// O_LARGEFILE there: the first fails, and the second silently follows a link.
public static class LinuxOpenFlags
{
    internal static readonly AsyncLocal<Architecture?> ArchitectureForTests = new();
    private static Architecture Current => ArchitectureForTests.Value ?? RuntimeInformation.ProcessArchitecture;

    // The architectures whose flags and struct stat this code knows. Every other one is refused before an open.
    public static bool Known => Current is Architecture.X64 or Architecture.Arm64;
    public static bool Arm64 => Current == Architecture.Arm64;
    public static int Directory => Arm64 ? 0x4000 : 0x10000;
    public static int NoFollow => Arm64 ? 0x8000 : 0x20000;
    public const int CloseOnExec = 0x80000;
    public const int NonBlocking = 0x800;
    public const int PathOnly = 0x200000;
}
