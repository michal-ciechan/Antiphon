using System.Runtime.CompilerServices;

namespace Antiphon.Tests.Shared;

/// <summary>
/// macOS gives every process a TMPDIR under /var/folders, and /var is a symlink to /private/var. The checkpoint layer
/// refuses linked roots, and git reports work trees by their real path, so a temporary root spelled through /var reads
/// as linked and as a different work tree. Each test host (and every child it starts) therefore uses the real spelling.
/// Only the system link is resolved (docs/native-platforms.md); other OSes and other TMPDIR values are untouched.
/// </summary>
internal static class MacCanonicalTempDirectory
{
    [ModuleInitializer]
    internal static void Canonicalize()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var current = Environment.GetEnvironmentVariable("TMPDIR");
        if (current is null || !current.StartsWith("/var/", StringComparison.Ordinal)) return;
        Environment.SetEnvironmentVariable("TMPDIR", "/private" + current);
    }
}
