using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace Antiphon.PtyHost;

internal static class LinuxHostDiagnostics
{
    private const int MaxProcesses = 8;
    private const int MaxStatBytes = 2048;

    internal static string Describe(int pid, Func<int, Stream>? openStat = null)
    {
        var chain = new StringBuilder($"pid {pid} ancestry=");
        var seen = new HashSet<int>();
        Span<byte> buffer = stackalloc byte[MaxStatBytes];
        while (seen.Count < MaxProcesses && seen.Add(pid))
        {
            if (ReadStat(pid, openStat, buffer) is not { } stat)
                return chain.Append("unavailable").ToString();

            chain.Append($"{pid}/{stat.Parent}/{stat.Group}/{stat.Session}/{stat.Start}");
            if (pid == 1 || stat.Parent == 0)
                return chain.ToString();

            chain.Append('>');
            pid = stat.Parent;
        }
        return chain.Append("truncated").ToString();
    }

    private static (int Parent, int Group, int Session, ulong Start)? ReadStat(
        int pid, Func<int, Stream>? openStat, Span<byte> buffer)
    {
        int count;
        try
        {
            using var stream = openStat?.Invoke(pid) ?? new FileStream(
                $"/proc/{pid}/stat", FileMode.Open, FileAccess.Read, FileShare.ReadWrite, bufferSize: 1);
            count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        // A partial record could end in the middle of comm or a number.
        if (count == buffer.Length)
            return null;

        // comm can contain spaces and ')' characters. Never emit it, even on a parse failure.
        var text = Encoding.ASCII.GetString(buffer[..count]);
        var end = text.LastIndexOf(')');
        if (!text.StartsWith($"{pid} (", StringComparison.Ordinal) || end < 0 ||
            end + 2 >= text.Length || text[end + 1] != ' ')
            return null;

        // The suffix begins at field 3 (state). Read PPID, PGID, SID and starttime (4, 5, 6, 22).
        var fields = text[(end + 2)..].Split(' ', 21);
        if (fields.Length < 20 || fields[0].Length != 1 ||
            !int.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var parent) ||
            !int.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var group) ||
            !int.TryParse(fields[3], NumberStyles.None, CultureInfo.InvariantCulture, out var session) ||
            !ulong.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out var start))
            return null;

        return (parent, group, session, start);
    }

    internal static PosixSignalRegistration? TryRegister(PosixSignal signal, Action<PosixSignal> observe)
    {
        try
        {
            // Leave the default disposition intact. This is only a receipt.
            return PosixSignalRegistration.Create(signal, _ => observe(signal));
        }
        catch
        {
            // Failure to observe one signal must not prevent startup or other registrations.
            return null;
        }
    }
}
