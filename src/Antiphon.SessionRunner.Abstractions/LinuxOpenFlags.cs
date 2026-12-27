using System.Runtime.InteropServices;

namespace Antiphon.SessionRunner;

// arm64 Linux gives these two open(2) flags other values than x64. The x64 values mean O_DIRECT and
// O_LARGEFILE there: the first fails, and the second silently follows a link.
internal static class LinuxOpenFlags
{
    // The architectures whose flags and struct stat this code knows. Every other one is refused before an open.
    internal static readonly bool Known = RuntimeInformation.ProcessArchitecture is Architecture.X64 or Architecture.Arm64;
    internal static readonly bool Arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
    internal static readonly int Directory = Arm64 ? 0x4000 : 0x10000;
    internal static readonly int NoFollow = Arm64 ? 0x8000 : 0x20000;
    internal const int CloseOnExec = 0x80000;
    internal const int NonBlocking = 0x800;
    internal const int PathOnly = 0x200000;
}
