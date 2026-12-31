using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-1441 (CARD-1432 F-1, D-1). A non-inspection runner git child never runs a foreground
/// auto gc or auto maintenance. The environment form of <c>-c</c> (<c>GIT_CONFIG_COUNT/KEY_n/VALUE_n</c>)
/// leaves the argument vector unchanged. Inspection already isolates config and sets both keys.
/// </summary>
internal static class RunnerGitProcess
{
    // A fetch can exit on SIGTERM without waiting for remote-http and its children.
    // Walk just this invocation before sending the signal, while ancestry is still visible.
    internal static List<(int Pid, LinuxProcessIdentity Identity)> CaptureFetchHelpers(int fetchPid)
    {
        var helpers = new List<(int Pid, LinuxProcessIdentity Identity)>();
        for (var index = -1; index < helpers.Count; index++)
        {
            var parent = index < 0 ? fetchPid : helpers[index].Pid;
            var first = helpers.Count;
            foreach (var task in Directory.EnumerateDirectories($"/proc/{parent}/task"))
            {
                foreach (var token in File.ReadAllText(task + "/children").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (!int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out var pid)
                        || LinuxProcessIdentity.TryRead(pid) is not { } identity) continue;
                    // Reject a recycled child id between the children list and the identity read.
                    var stat = File.ReadAllText($"/proc/{pid}/stat");
                    var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                    if (fields.Length > 1 && int.TryParse(fields[1], out var ppid) && ppid == parent)
                        helpers.Add((pid, identity));
                }
            }
            // Never follow a recycled intermediate parent into another process's tree.
            if (index >= 0 && first != helpers.Count && LinuxProcessIdentity.TryRead(parent) != helpers[index].Identity)
                helpers.RemoveRange(first, helpers.Count - first);
        }
        return helpers;
    }

    internal static void StopFetchHelpers(List<(int Pid, LinuxProcessIdentity Identity)> helpers)
    {
        for (var i = helpers.Count - 1; i >= 0; i--)
        {
            var (pid, identity) = helpers[i];
            try
            {
                // Bind first so even reuse after the exact kernel start-time check is safe.
                using var signal = LinuxProcessSignal.Bind(pid);
                if (signal is not null && LinuxProcessIdentity.TryRead(pid) == identity) signal.Send();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                // Best effort for each helper, independent of siblings.
            }
        }
    }

    // Keep the Git diagnostic but never copy a credential-bearing URL into a lease or heartbeat.
    internal static string FetchDiagnostic(string stderr)
    {
        var safe = Regex.Replace(stderr, @"://[^\s'""<>]+", "://[redacted]", RegexOptions.NonBacktracking)
            .ReplaceLineEndings(" ").Trim();
        return safe.Length <= 4096 ? safe : safe[..4096];
    }

    /// <summary>Appends <c>gc.auto=0</c> and <c>maintenance.auto=false</c> after any existing entries.</summary>
    internal static void DisableAutoMaintenance(ProcessStartInfo start)
    {
        var count = 0;
        if (start.Environment.TryGetValue("GIT_CONFIG_COUNT", out var existing) && existing is not null
            && (!int.TryParse(existing, NumberStyles.None, CultureInfo.InvariantCulture, out count) || count < 0))
            throw new InvalidOperationException("git_config_count_invalid");
        Add(start, ref count, "gc.auto", "0");
        Add(start, ref count, "maintenance.auto", "false");
        start.Environment["GIT_CONFIG_COUNT"] = count.ToString(CultureInfo.InvariantCulture);
    }

    private static void Add(ProcessStartInfo start, ref int index, string key, string value)
    {
        var suffix = index.ToString(CultureInfo.InvariantCulture);
        start.Environment["GIT_CONFIG_KEY_" + suffix] = key;
        start.Environment["GIT_CONFIG_VALUE_" + suffix] = value;
        index++;
    }
}
