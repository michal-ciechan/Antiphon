namespace Antiphon.PtyHost;

internal static class LinuxHostDiagnostics
{
    internal static string Describe(int pid, Func<int, Stream>? openStat = null) => $"pid {pid}";
}
