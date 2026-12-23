using System.Runtime.Versioning;

namespace Antiphon.HostCleanup.Diagnostics;

// The first other process Restart Manager reports holding path open, for a checkpoint read-stall refusal.
// Moved from CheckpointNativeIo.WindowsHolder; WindowsCheckpointNativePlatform receives it as its holder.
[SupportedOSPlatform("windows")]
internal static class WindowsFileUseHolder
{
    internal static string? Find(string path)
    {
        var source = new NativeWindowsFileUseSource();
        if (source.Start(out var session) != 0) return null;
        try
        {
            if (source.Register(session, [path]) != 0) return null;
            var list = source.List(session, 8);
            if (list.Error != 0) return null;
            var self = Environment.ProcessId;
            foreach (var row in list.Processes)
            {
                if (row.Pid == self || string.IsNullOrWhiteSpace(row.Name) || row.Name == "[unavailable]") continue;
                return row.Name;
            }
            return null;
        }
        finally { source.End(session); }
    }
}
