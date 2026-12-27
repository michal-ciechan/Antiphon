using System.IO;
using System.Runtime.InteropServices;

namespace Antiphon.HostCleanup.Checkpoints;

internal static class X64OpenFlags
{
    /// <summary>
    /// The open(2) flags of this machine for flags written with the x64 values. arm64 has other values for O_DIRECTORY
    /// and O_NOFOLLOW; the x64 ones mean O_DIRECT and O_LARGEFILE there: the first fails, and the second silently
    /// follows a link. Every other flag used here is the same on both. An architecture not known here is refused.
    /// </summary>
    internal static int ForThisMachine(int x64) => For(RuntimeInformation.ProcessArchitecture, x64);

    internal static int For(Architecture architecture, int x64) => architecture switch
    {
        Architecture.X64 => x64,
        Architecture.Arm64 => (x64 & ~0x30000) | ((x64 & 0x10000) != 0 ? 0x4000 : 0) | ((x64 & 0x20000) != 0 ? 0x8000 : 0),
        _ => throw new IOException("the open flags of this architecture are unknown: " + architecture),
    };
}
