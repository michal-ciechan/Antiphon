using System.Diagnostics;
using System.Management;
using System.Security.Cryptography;
using Antiphon.Agents.Pty;
using Antiphon.PtyHost.Protocol;
using Antiphon.PtyHost.Client;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Agents.SessionRunner;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Antiphon.TestSupport;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Agents;

// These observer handles are separate from the cleanup implementation and survive manifest removal.
internal sealed class OwnedPtyWitness : IAsyncDisposable
{
    internal sealed record Entry(Process Process, DateTime Start, string Image, string Role, int Parent);
    internal readonly List<Entry> Entries = [];
    private string? _logPath;
    public static async Task<OwnedPtyWitness> CaptureAsync(string manifestDir, Guid sessionId, CancellationToken ct)
    {
        var witness = new OwnedPtyWitness();
        try
        {
            var manifest = PtyHostManifest.TryLoad(PtyHostManifest.PathFor(manifestDir, sessionId));
            manifest.ShouldNotBeNull("independent manifest witness");
            manifest.SessionId.ShouldBe(sessionId);
            var log = Path.Combine(Path.GetDirectoryName(manifestDir)!, "logs", sessionId.ToString("N") + ".log");
            witness._logPath = log;
            Console.WriteLine($"C1020 platform={System.Runtime.InteropServices.RuntimeInformation.OSDescription} session={sessionId:D} manifest={PtyHostManifest.PathFor(manifestDir, sessionId)} linger-hours=0.02 build={typeof(OwnedPtyWitness).Assembly.Location}");
            witness.Add(manifest.HostPid, "host", 0);
            manifest.ChildPid.ShouldNotBeNull("nonempty child witness");
            witness.Add(manifest.ChildPid.Value, "child", manifest.HostPid);
            if (OperatingSystem.IsWindows())
            {
                using var query = new ManagementObjectSearcher("SELECT ProcessId,ParentProcessId,Name FROM Win32_Process");
                using var rows = query.Get();
                var processes = rows.Cast<ManagementObject>().Select(x =>
                    (Pid: Convert.ToInt32(x["ProcessId"]), Parent: Convert.ToInt32(x["ParentProcessId"]), Name: (string)x["Name"])).ToArray();
                var parents = new HashSet<int> { manifest.HostPid };
                bool changed;
                do
                {
                    changed = false;
                    foreach (var row in processes.Where(x => parents.Contains(x.Parent)).ToArray())
                    {
                        if (!parents.Add(row.Pid)) continue;
                        changed = true;
                        if (witness.Entries.All(x => x.Process.Id != row.Pid))
                            witness.Add(row.Pid, row.Name.Equals("OpenConsole.exe", StringComparison.OrdinalIgnoreCase) ? "console" : "descendant", row.Parent);
                    }
                } while (changed);
                witness.Entries.ShouldContain(x => x.Role == "console", "nonempty Windows console witness");
                var host = witness.Entries.Single(x => x.Role == "host").Process;
                var conpty = host.Modules.Cast<ProcessModule>().Single(x =>
                    string.Equals(x.ModuleName, ConPtyRedistributable.DllName, StringComparison.OrdinalIgnoreCase)).FileName;
                ConPtyRedistributable.VerifyShippedHashes(conpty).Ok.ShouldBeTrue("modern-package-provenance");
                Console.WriteLine($"C1020 package={ConPtyRedistributable.PackageId} version={ConPtyRedistributable.PackageVersion}");
                var hostImage = witness.Entries.Single(x => x.Role == "host").Image;
                foreach (var binary in witness.Entries.Select(x => x.Image).Concat(new[]
                {
                    conpty, Path.Combine(Path.GetDirectoryName(hostImage)!, "Antiphon.PtyHost.dll"),
                    typeof(Antiphon.SessionRunner.SessionRunnerRuntime).Assembly.Location,
                    typeof(OwnedPtyWitness).Assembly.Location,
                }).Distinct())
                {
                    using var content = File.OpenRead(binary);
                    Console.WriteLine($"C1020 binary={binary} sha256={Convert.ToHexStringLower(SHA256.HashData(content))} version={FileVersionInfo.GetVersionInfo(binary).FileVersion}");
                }
                using var commandQuery = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId={manifest.HostPid}");
                using var commands = commandQuery.Get();
                var command = commands.Cast<ManagementObject>().Single()["CommandLine"]?.ToString();
                command.ShouldNotBeNull();
                command.ShouldContain("--linger-hours 0.02", customMessage: "actual-linger-argument");
                Console.WriteLine("C1020 host-command=" + command);
                (await LiveFixtureText.ReadAsync(log, cancellationToken: ct))
                    .ShouldContain("pty backend: ModernConPty (requested 'modern')");
            }
            TestOwnedPtyHost.ValidateWitnesses(witness.Entries.Select(x => (x.Role, !Exited(x.Process))), OperatingSystem.IsWindows());
            foreach (var entry in witness.Entries)
            {
                entry.Process.HasExited.ShouldBeFalse("alive-before: " + entry.Role);
                Console.WriteLine($"C1020 witness session={sessionId:D} role={entry.Role} pid={entry.Process.Id} start={entry.Start:O} parent={entry.Parent} image={entry.Image} alive=true at={DateTime.UtcNow:O}");
            }
            return witness;
        }
        catch { foreach (var entry in witness.Entries) entry.Process.Dispose(); throw; }
    }

    private void Add(int pid, string role, int parent)
    {
        var process = Process.GetProcessById(pid);
        try { Entries.Add(new(process, process.StartTime.ToUniversalTime(), process.MainModule!.FileName, role, parent)); }
        catch { process.Dispose(); throw; }
    }

    internal static bool Exited(Process process)
    {
        if (process.HasExited) return true;
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            var stat = File.ReadAllText($"/proc/{process.Id}/stat");
            return stat[(stat.LastIndexOf(')') + 2)] is 'Z' or 'X';
        }
        catch (IOException ex) when (ex is not FileNotFoundException && ex.HResult == 3) { return true; } // ESRCH: reaped after open.
        catch (FileNotFoundException) { return true; }
        catch (DirectoryNotFoundException) { return true; }
    }

    public void AssertAlive()
    {
        foreach (var entry in Entries)
            Exited(entry.Process).ShouldBeFalse("detach-" + entry.Role + "-alive");
    }

    public void AssertExited()
    {
        if (_logPath is not null && File.Exists(_logPath))
            Console.WriteLine("C1020 host-log-ending\n" + LiveFixtureText.ReadWithRetryAsync(_logPath).GetAwaiter().GetResult());
        foreach (var entry in Entries)
        {
            var exited = Exited(entry.Process);
            Console.WriteLine($"C1020 witness role={entry.Role} pid={entry.Process.Id} exited={exited} at={DateTime.UtcNow:O}");
            exited.ShouldBeTrue(entry.Role + "-exited-at-return");
        }
    }

    public void Release()
    {
        foreach (var entry in Entries) entry.Process.Dispose();
        Entries.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            foreach (var entry in Entries)
            {
                if (Exited(entry.Process)) continue;
                using var current = Process.GetProcessById(entry.Process.Id);
                current.StartTime.ToUniversalTime().ShouldBe(entry.Start, "emergency generation must match");
                current.Kill(entireProcessTree: true);
            }
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (Entries.Any(x => !Exited(x.Process))) await Task.Delay(20, deadline.Token);
        }
        finally { Release(); }
    }
}
