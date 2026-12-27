using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Infrastructure.Git;

namespace Antiphon.Tests.TestHelpers;

internal static class RepositoryJournalCrashWorker
{
    internal const string Marker = "ANTIPHON_C452_JOURNAL_WORKER";
    internal sealed record Request(string Repository, string Ready, string Cut);

    internal static async Task RunAsync(string encoded)
    {
        var request = JsonSerializer.Deserialize<Request>(encoded)
            ?? throw new InvalidOperationException("Missing journal worker request");
        var repository = Path.GetFullPath(request.Repository);
        var ready = Path.GetFullPath(request.Ready);
        var tempRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        if (!repository.StartsWith(tempRoot, StringComparison.Ordinal)
            || !Path.GetFileName(repository).StartsWith("antiphon-c452-", StringComparison.Ordinal)
            || !ready.StartsWith(tempRoot, StringComparison.Ordinal)
            || request.Cut is not ("first" or "started" or "completed" or "admit" or "writer"))
            throw new InvalidOperationException("Unowned journal crash worker");

        if (request.Cut == "writer")
        {
            new Thread(() =>
            {
                while (Console.ReadLine() is { } line)
                {
                    File.AppendAllText(ready, line);
                    Console.WriteLine(line);
                }
                Environment.Exit(0);
            }).Start();
            ExitThread(0);
        }

        if (request.Cut == "admit")
        {
            var start = new ProcessStartInfo("git", "--version") { UseShellExecute = false };
            await RepositoryChildJournal.BeginGitAsync(repository, null, start, null, CancellationToken.None);
            var started = await RepositoryChildJournal.BeginGitAsync(repository, null, start, null, CancellationToken.None);
            using var child = Process.Start(start)!;
            await started.StartedAsync(child, CancellationToken.None);
            await child.WaitForExitAsync();
            return;
        }

        string? previousHash = null;
        async Task Pause(string temporary)
        {
            var marker = ready + ".tmp";
            await File.WriteAllTextAsync(marker, JsonSerializer.Serialize(new { temporary, worker = Environment.ProcessId, previousHash }));
            File.Move(marker, ready);
            await Task.Delay(Timeout.InfiniteTimeSpan);
        }

        if (request.Cut == "first")
        {
            RepositoryChildJournal.BeforeReplaceForTests = Pause;
            await RepositoryChildJournal.BeginAsync(repository, CancellationToken.None);
        }
        else
        {
            var journal = await RepositoryChildJournal.BeginAsync(repository, CancellationToken.None);
            if (request.Cut == "started")
            {
                previousHash = await PriorHashAsync(repository);
                RepositoryChildJournal.BeforeReplaceForTests = Pause;
                await journal.StartedAsync(999999, DateTime.UtcNow.Ticks, CancellationToken.None);
            }
            else
            {
                var start = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
                start.ArgumentList.Add("-NoProfile");
                start.ArgumentList.Add("-Command");
                start.ArgumentList.Add("Start-Sleep -Seconds 90");
                using var sleeper = Process.Start(start)!;
                await journal.StartedAsync(sleeper.Id, sleeper.StartTime.ToUniversalTime().Ticks, CancellationToken.None);
                sleeper.Kill(entireProcessTree: true);
                await sleeper.WaitForExitAsync();
                previousHash = await PriorHashAsync(repository);
                RepositoryChildJournal.BeforeReplaceForTests = Pause;
                await journal.StartedAsync(sleeper.Id, startTicks: null, CancellationToken.None);
            }
        }
        throw new InvalidOperationException("Journal crash barrier did not fire");
    }

    [DllImport("libc", EntryPoint = "pthread_exit")]
    private static extern void ExitThread(nint result);

    private static async Task<string> PriorHashAsync(string repository)
    {
        var common = await new LandingGit().CommonDirectoryAsync(repository, CancellationToken.None);
        var record = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
        return Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(record)));
    }
}
