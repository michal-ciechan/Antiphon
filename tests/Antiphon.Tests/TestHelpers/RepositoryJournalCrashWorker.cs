using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.Git;

namespace Antiphon.Tests.TestHelpers;

internal static class RepositoryJournalCrashWorker
{
    internal const string Marker = "ANTIPHON_C452_JOURNAL_WORKER";
    internal sealed record Request(string Repository, string Ready, string Cut, string? Helper = null);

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
            || request.Cut is not ("first" or "started" or "completed" or "admit" or "writer" or "intent" or "restart" or "launch"
                or "cleared-environment" or "handover" or "main-thread-ended" or "unreadable"))
            throw new InvalidOperationException("Unowned journal crash worker");

        if (request.Cut == "intent")
        {
            var intent = await RepositoryChildJournal.BeginAsync(repository, CancellationToken.None);
            Console.WriteLine("ready");
            await Task.Delay(Timeout.InfiniteTimeSpan);
            GC.KeepAlive(intent);
        }

        if (request.Cut == "restart")
        {
            var start = new ProcessStartInfo("git");
            var intent = await RepositoryChildJournal.BeginGitAsync(repository, null, start, null, default);
            var started = await RepositoryChildJournal.BeginGitAsync(repository, null, start, null, default);
            await started.StartedAsync(Environment.ProcessId, DateTime.UtcNow.Ticks, default);
            var completed = await RepositoryChildJournal.BeginGitAsync(repository, null, start, null, default);
            await completed.StartedAsync(Environment.ProcessId, null, default);
            await RepositoryChildJournal.BeginAsync(repository, new RepositoryChildTag(Guid.NewGuid(), "land-verifier"), default);
            GC.KeepAlive((intent, started, completed));
            return;
        }

        if (request.Cut is "cleared-environment" or "handover" or "main-thread-ended" or "unreadable")
        {
            // Reap even the short-lived successors. Never make the shared test process a subreaper.
            if (Prctl(36, 1) != 0) throw new IOException("PR_SET_CHILD_SUBREAPER failed");
            using var server = Process.Start(Worker(request with { Cut = "launch", Helper = request.Cut }))!;
            await server.WaitForExitAsync();
            if (server.ExitCode != 137) throw new IOException($"server exited {server.ExitCode}");
            Console.WriteLine("adopted");
            while (WaitPid(-1, out _, 0) > 0 || Marshal.GetLastPInvokeError() == 4) { }
            return;
        }

        if (request.Cut == "launch")
        {
            Console.WriteLine(Environment.ProcessId);
            var kind = request.Helper!;
            var start = kind == "handover" ? new ProcessStartInfo("setsid")
            {
                ArgumentList = { "perl", "-e", Handover, ready }
            } : Worker(request with { Cut = "writer" });
            var journal = await RepositoryChildJournal.BeginGitAsync(repository, null, start, null, default);
            if (kind == "cleared-environment")
            {
                start.Environment.Clear();
                ConfigureWorker(start, request with { Cut = "writer" });
            }
            using var helper = Process.Start(start)!;
            await Task.Delay(Timeout.InfiniteTimeSpan);
            GC.KeepAlive(journal);
        }

        if (request.Cut == "writer")
        {
            if (request.Helper == "unreadable" && Prctl(4, 0) != 0) throw new IOException("PR_SET_DUMPABLE failed");
            Console.WriteLine(Environment.ProcessId);
            void Write()
            {
                while (Console.ReadLine() is { } line)
                {
                    File.AppendAllText(ready, line);
                    Console.WriteLine(line);
                }
                Environment.Exit(0);
            }
            if (request.Helper != "main-thread-ended") Write();
            new Thread(Write).Start();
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

    private static ProcessStartInfo Worker(Request request)
    {
        var start = new ProcessStartInfo("setsid") { ArgumentList = { "dotnet", typeof(StartupHook).Assembly.Location } };
        ConfigureWorker(start, request);
        return start;
    }

    private static void ConfigureWorker(ProcessStartInfo start, Request request)
    {
        start.Environment[StartupHook.Variable] = typeof(StartupHook).Assembly.Location;
        start.Environment[Marker] = JsonSerializer.Serialize(request);
    }

    private const string Handover = """
        use IO::Select;
        $| = 1;
        my $in = IO::Select->new(\*STDIN);
        open my $out, ">>", $ARGV[0] or die $!;
        print "$$\n";
        while (1) {
            my $readable = $in->can_read(0.020);
            my $pid = fork();
            die $! unless defined $pid;
            exit if $pid;
            next unless $readable;
            my $line = <STDIN>;
            exit unless defined $line;
            chomp $line;
            syswrite $out, $line;
            print "$line\n";
        }
        """;

    [DllImport("libc", EntryPoint = "prctl")]
    private static extern int Prctl(int option, nint value, nint b = 0, nint c = 0, nint d = 0);

    [DllImport("libc", EntryPoint = "waitpid", SetLastError = true)]
    private static extern int WaitPid(int pid, out int status, int flags);

    [DllImport("libc", EntryPoint = "pthread_exit")]
    private static extern void ExitThread(nint result);

    private static async Task<string> PriorHashAsync(string repository)
    {
        var common = await new LandingGit().CommonDirectoryAsync(repository, CancellationToken.None);
        var record = Directory.EnumerateFiles(Path.Combine(common, "antiphon", "children"), "*.json").Single();
        return Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(record)));
    }
}
