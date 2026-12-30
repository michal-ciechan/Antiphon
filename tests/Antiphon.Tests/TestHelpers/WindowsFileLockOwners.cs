using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Antiphon.Tests.TestHelpers;

// Diagnostic only: no RmShutdown/RmRestart imports, and never controls a reported holder.
internal static class WindowsFileLockOwners
{
    internal static async Task<string> QueryAsync(string[] paths)
    {
        if (!OperatingSystem.IsWindows()) return "holder unknown: Windows required";
        var scratch = Directory.CreateTempSubdirectory("c1515-diagnostic-").FullName;
        Process? child = null;
        DateTime generation = default;
        Task<string>? stdout = null, stderr = null;
        try
        {
            var script = Path.Combine(scratch, "query.ps1");
            await File.WriteAllTextAsync(script, """
                $ErrorActionPreference = 'Stop'
                $assembly = [Reflection.Assembly]::LoadFrom($args[0])
                $type = $assembly.GetType('Antiphon.Tests.TestHelpers.WindowsFileLockOwners', $true)
                $method = $type.GetMethod('RunWorker', [Reflection.BindingFlags]'Public,Static')
                [Console]::Write($method.Invoke($null, [object[]]@($args[1])))
                """, Encoding.ASCII);
            var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true,
                WorkingDirectory = scratch, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "-NoProfile", "-File", script, typeof(WindowsFileLockOwners).Assembly.Location, JsonSerializer.Serialize(paths) })
                start.ArgumentList.Add(arg);
            child = Process.Start(start) ?? throw new IOException("diagnostic_start_failed");
            generation = child.StartTime.ToUniversalTime();
            stdout = child.StandardOutput.ReadToEndAsync(); stderr = child.StandardError.ReadToEndAsync();
            try
            {
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await child.WaitForExitAsync(budget.Token);
                await Task.WhenAll(stdout, stderr).WaitAsync(budget.Token);
                return child.ExitCode == 0 ? await stdout : "holder unknown: diagnostic failed " + await stderr;
            }
            catch (OperationCanceledException)
            {
                return "holder unknown: diagnostic timed out; owned child termination/join required";
            }
        }
        finally
        {
            // The only child we may terminate is the exact Process.Start result above.
            if (child is not null)
            {
                try
                {
                    using var join = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    if (!child.HasExited)
                    {
                        if (child.StartTime.ToUniversalTime() != generation) throw new IOException("diagnostic generation changed");
                        child.Kill(entireProcessTree: true);
                    }
                    await child.WaitForExitAsync(join.Token);
                    if (stdout is not null && stderr is not null) await Task.WhenAll(stdout, stderr).WaitAsync(join.Token);
                }
                catch (Exception ex) { throw new DiagnosticCleanupException("Owned diagnostic child cleanup failed; retained " + scratch, ex); }
                finally { child.Dispose(); }
            }
            ReadOnlyDirectory.Delete(scratch);
        }
    }

    internal sealed class DiagnosticCleanupException(string message, Exception inner) : IOException(message, inner);

    public static string RunWorker(string pathsJson) => WindowsLockDiagnostics.QueryFiles(JsonSerializer.Deserialize<string[]>(pathsJson)!);
}
