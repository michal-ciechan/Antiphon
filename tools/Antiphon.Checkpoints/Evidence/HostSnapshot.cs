using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Antiphon.Checkpoints;

public static class HostSnapshot
{
    internal static ReportHost Report() => new()
    {
        Os = RuntimeInformation.OSDescription.Trim(),
        Cores = Environment.ProcessorCount,
        MemAvailableMb = ReadMemAvailableMb(),
        LoadAvg = ReadLoad(),
    };

    public static string Capture(string? slotsEndpoint = null)
    {
        var text = new System.Text.StringBuilder();
        text.AppendLine("os=" + RuntimeInformation.OSDescription.Trim());
        text.AppendLine("cores=" + Environment.ProcessorCount);
        text.AppendLine("memAvailableMb=" + ReadMemAvailableMb());
        text.AppendLine("loadAvg=" + ReadLoad());
        text.AppendLine("dotnet=" + ReadDotnetVersion(Environment.CurrentDirectory));
        text.AppendLine("buildSlots=" + (slotsEndpoint ?? "(not probed)"));
        return text.ToString();
    }

    public static long ReadMemAvailableMb()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/meminfo"))
        {
            foreach (var line in File.ReadLines("/proc/meminfo"))
            {
                if (!line.StartsWith("MemAvailable:", StringComparison.Ordinal))
                    continue;
                var digits = new string(line.Where(char.IsDigit).ToArray());
                if (long.TryParse(digits, out var kb))
                    return kb / 1024;
            }
        }

        return GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (1024 * 1024);
    }

    public static string ReadLoad()
    {
        if (OperatingSystem.IsLinux() && File.Exists("/proc/loadavg"))
            return File.ReadAllText("/proc/loadavg").Trim();
        return "n/a";
    }

    // `dotnet --version` answered once per host process for each set of inputs that can change it (round 8a: a test
    // host captured it 53 times with one answer). A failed probe ("unknown") is not kept. Group-110 round 40: one
    // probe per key at a time; callers that arrive while it runs share its answer (two parallel captures started two).
    private static readonly ConcurrentDictionary<string, Lazy<string>> DotnetVersions = new(StringComparer.Ordinal);

    internal static string ReadDotnetVersion(string workingDirectory) =>
        CachedDotnetVersion(DotnetVersionKey(workingDirectory, Environment.GetEnvironmentVariables()),
            () => ProbeVersion(new ProcessStartInfo("dotnet", "--version")
            {
                WorkingDirectory = workingDirectory, RedirectStandardOutput = true, UseShellExecute = false,
            }, TimeSpan.FromSeconds(15)));

    internal static string CachedDotnetVersion(string key, Func<string> probe)
    {
        var entry = DotnetVersions.GetOrAdd(key, _ => new Lazy<string>(probe, LazyThreadSafetyMode.ExecutionAndPublication));
        string read;
        try
        {
            read = entry.Value;
        }
        catch
        {
            DotnetVersions.TryRemove(new KeyValuePair<string, Lazy<string>>(key, entry));
            throw;
        }

        // A failure is shared by the callers that waited for it, then dropped: the next caller probes again.
        if (read.Length == 0 || read == "unknown")
            DotnetVersions.TryRemove(new KeyValuePair<string, Lazy<string>>(key, entry));
        return read;
    }

    /// <summary>
    /// What the muxer's answer depends on: the working directory and the global.json it resolves from there (path,
    /// size and write time, so an edit is a new key), PATH (which dotnet starts), and every DOTNET_ variable
    /// (DOTNET_ROOT and the SDK resolver settings among them).
    /// </summary>
    internal static string DotnetVersionKey(string workingDirectory, System.Collections.IDictionary environment)
    {
        var key = new System.Text.StringBuilder();
        var cwd = Path.GetFullPath(workingDirectory);
        key.Append("cwd=").Append(cwd).Append('\0');
        for (var dir = new DirectoryInfo(cwd); dir is not null; dir = dir.Parent)
        {
            var global = new FileInfo(Path.Combine(dir.FullName, "global.json"));
            if (!global.Exists) continue;
            key.Append("global.json=").Append(global.FullName).Append('|').Append(global.Length).Append('|')
                .Append(global.LastWriteTimeUtc.Ticks).Append('\0');
            break;
        }

        var names = new List<string>();
        foreach (var name in environment.Keys.OfType<string>())
        {
            if (name.Equals("PATH", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("DOTNET_", StringComparison.OrdinalIgnoreCase))
                names.Add(name);
        }

        names.Sort(StringComparer.OrdinalIgnoreCase);
        foreach (var name in names)
            key.Append(name).Append('=').Append(environment[name]).Append('\0');
        return key.ToString();
    }

    /// <summary>
    /// The trimmed stdout of <paramref name="start"/>, or "unknown" when it cannot start, fails, or has not both closed its
    /// stdout and exited within <paramref name="timeout"/> (then its tree is killed). Group-110 round 40: stdout is
    /// read asynchronously inside the same bound; a blocking read before the wait never timed out a child that hung
    /// with its stdout open, and every caller sharing the probe (CachedDotnetVersion) would wait with it.
    /// </summary>
    internal static string ProbeVersion(ProcessStartInfo start, TimeSpan timeout)
    {
        try
        {
            using var process = Process.Start(start);
            if (process is null)
                return "unknown";
            var clock = Stopwatch.StartNew();
            var read = process.StandardOutput.ReadToEndAsync();
            var done = false;
            try
            {
                if (read.Wait(timeout))
                {
                    var left = timeout - clock.Elapsed;
                    done = process.WaitForExit(left > TimeSpan.Zero ? left : TimeSpan.Zero);
                }

                return done ? read.Result.Trim() : "unknown";
            }
            finally
            {
                if (!done)
                {
                    try { process.Kill(entireProcessTree: true); }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
        }
        catch
        {
            return "unknown";
        }
    }
}
