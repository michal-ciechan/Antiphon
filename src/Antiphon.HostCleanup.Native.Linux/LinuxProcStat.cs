using System.Globalization;

namespace Antiphon.HostCleanup.Checkpoints;

// Linked into SessionRunner.Contracts so all readers use the checkpoint kernel identity
// without making the server or the recovery CLI depend on the checkpoint cleanup stack.
internal static class LinuxProcStat
{
    internal static string BootId() => File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim();

    internal static string PidNamespace() => new FileInfo("/proc/self/ns/pid").LinkTarget ?? "unknown";

    internal static (long Token, char State) Read(int pid, Func<string, string> read)
    {
        var stat = read($"/proc/{pid}/stat");
        return TryParse(stat, out var token, out var state)
            ? (token, state) : throw new IOException("invalid proc starttime");
    }

    internal static bool TryParse(string stat, out long token, out char state)
    {
        token = 0;
        state = default;
        // comm (field 2) can contain spaces and parentheses. Only the final ')' ends it.
        var endName = stat.LastIndexOf(')');
        if (endName < 0 || endName + 2 >= stat.Length) return false;
        var fields = stat[(endName + 2)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length <= 19 || fields[0].Length != 1
            || !long.TryParse(fields[19], NumberStyles.None, CultureInfo.InvariantCulture, out token))
            return false;
        state = fields[0][0];
        return true;
    }
}
