using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.GitHub;

/// <summary>Reads the latest conclusive master push in one bounded, authenticated Actions window.</summary>
public sealed class GhMasterCiRunReader : IMasterCiRunReader
{
    private const string Host = "github.com";
    private const string Branch = "master";
    private const string Trigger = "push";
    private const int RunLimit = 20;
    private const int StdoutLimit = 64 * 1024;
    private const int StderrLimit = 4 * 1024;
    private const int TokenLimit = 4 * 1024;
    private const string Fields =
        "workflowDatabaseId,databaseId,number,attempt,headBranch,headSha,event,status,conclusion,updatedAt";

    private readonly string _executable;
    private readonly string _repository;
    private readonly long _workflowId;
    private readonly string _tokenPath;
    private readonly ILogger<GhMasterCiRunReader> _logger;
    private readonly Func<ProcessStartInfo, CancellationToken, Task<GhCapture>> _run;
    private readonly Func<Process, bool> _startProcess;
    private readonly Action<Process> _killProcessTree;
    private int _readingToken;
    private Task? _pendingProcessCleanup;

    public GhMasterCiRunReader(string executable, string repository, long workflowId, string tokenPath,
        ILogger<GhMasterCiRunReader> logger)
        : this(executable, repository, workflowId, tokenPath, logger, run: null)
    {
    }

    internal GhMasterCiRunReader(string executable, string repository, long workflowId, string tokenPath,
        ILogger<GhMasterCiRunReader> logger, Func<ProcessStartInfo, CancellationToken, Task<GhCapture>>? run,
        Func<Process, bool>? startProcess = null, Action<Process>? killProcessTree = null)
    {
        _executable = executable;
        _repository = repository;
        _workflowId = workflowId;
        _tokenPath = tokenPath;
        _logger = logger;
        _run = run ?? RunProcessAsync;
        _startProcess = startProcess ?? (static process => process.Start());
        _killProcessTree = killProcessTree ?? (static process => process.Kill(entireProcessTree: true));
    }

    public async Task<MasterCiReadResult> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var started = Stopwatch.GetTimestamp();
        if (_workflowId <= 0 || string.IsNullOrWhiteSpace(_executable) || _executable.Contains('\0') ||
            !Regex.IsMatch(_repository, @"\Agithub\.com/[a-zA-Z0-9-]{1,39}/[a-zA-Z0-9_.-]{1,100}\z") ||
            _repository.EndsWith("/.", StringComparison.Ordinal) || _repository.EndsWith("/..", StringComparison.Ordinal))
        {
            return Finish(new(MasterCiReadOutcome.InvalidTarget));
        }

        var credentialStarted = Stopwatch.GetTimestamp();
        string? token;
        try
        {
            token = await ReadTokenAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Finish(new(MasterCiReadOutcome.CredentialTimeout));
        }
        finally
        {
            LogPhase("credential read", credentialStarted);
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (token is null)
            return Finish(new(MasterCiReadOutcome.CredentialUnavailable));

        var start = CreateStartInfo(token);
        GhCapture capture;
        try
        {
            capture = await _run(start, cancellationToken);
        }
        catch (Exception error) when (error is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return Finish(new(MasterCiReadOutcome.ProcessUnavailable));
        }
        finally
        {
            start.Environment.Remove("GH_TOKEN");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (capture.Refusal is { } refusal)
            return Finish(new(refusal));
        if (capture.Stdout.Length > StdoutLimit || capture.Stderr.Length > StderrLimit)
            return Finish(new(MasterCiReadOutcome.Truncated));
        if (capture.ExitCode != 0)
        {
            // gh supplies plain diagnostics here, without trustworthy structured reset headers.
            var rateLimited = Regex.IsMatch(Encoding.UTF8.GetString(capture.Stderr.Span),
                @"\bHTTP\s+(?:403|429)\b|\brate[\s-]+limit\b|\babuse detection\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            return Finish(new(rateLimited ? MasterCiReadOutcome.RateLimited : MasterCiReadOutcome.CommandFailed));
        }

        return Finish(ReadWindow(capture.Stdout));

        MasterCiReadResult Finish(MasterCiReadResult result)
        {
            cancellationToken.ThrowIfCancellationRequested();
            _logger.LogInformation("Master CI read {Outcome} in {ElapsedMs} ms",
                result.Outcome, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            return result;
        }
    }

    private async Task<string?> ReadTokenAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_tokenPath))
            return null;

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        var readToken = budget.Token;

        // Opening a local file is synchronous. Bound the caller's wait and allow at most one
        // outstanding open/read on this reader if the underlying filesystem stops responding.
        if (Interlocked.CompareExchange(ref _readingToken, 1, 0) != 0)
            throw new OperationCanceledException();

        var read = Task.Run(async () =>
        {
            try
            {
                readToken.ThrowIfCancellationRequested();
                using var file = new FileStream(_tokenPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete,
                    bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (!file.CanSeek)
                    return null;

                var bytes = await ReadCappedAsync(file, TokenLimit, readToken);
                if (bytes is null)
                    return null;

                var value = Encoding.UTF8.GetString(bytes.Value.Span).Trim();
                return value.Length != 0 && value.All(c => c is >= '!' and <= '~') ? value : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return null;
            }
            finally
            {
                Volatile.Write(ref _readingToken, 0);
            }
        });

        return await read.WaitAsync(readToken);
    }

    private ProcessStartInfo CreateStartInfo(string token)
    {
        var start = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var arg in new[]
        {
            "run", "list", "--repo", _repository, "--workflow", _workflowId.ToString(CultureInfo.InvariantCulture),
            "--branch", Branch, "--event", Trigger, "--limit", RunLimit.ToString(CultureInfo.InvariantCulture), "--json", Fields
        })
        {
            start.ArgumentList.Add(arg);
        }

        foreach (var name in new[]
        {
            "GITHUB_TOKEN", "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_REPO", "GH_DEBUG", "DEBUG", "GH_FORCE_TTY"
        })
            start.Environment.Remove(name);
        start.Environment["GH_TOKEN"] = token;
        start.Environment["GH_HOST"] = Host;
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment["GH_PAGER"] = "cat";
        start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        start.Environment["GH_NO_EXTENSION_UPDATE_NOTIFIER"] = "1";
        start.Environment["GH_TELEMETRY"] = "0";
        start.Environment["DO_NOT_TRACK"] = "1";
        start.Environment["NO_COLOR"] = "1";
        return start;
    }

    private MasterCiReadResult ReadWindow(ReadOnlyMemory<byte> stdout)
    {
        try
        {
            using var document = JsonDocument.Parse(stdout, new JsonDocumentOptions { MaxDepth = 4 });
            var rows = document.RootElement;
            if (rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > RunLimit)
                return new(MasterCiReadOutcome.InvalidResponse);

            var runsById = new Dictionary<long, (long Number, string Sha)>();
            var idsByRunNumber = new Dictionary<long, long>();
            var terminals = new Dictionary<(long Id, int Attempt), string>();
            MasterCiRun? latest = null;
            foreach (var row in rows.EnumerateArray())
            {
                // A scoped row must have all ten requested fields exactly once.
                if (row.ValueKind != JsonValueKind.Object || row.EnumerateObject().Count() != 10)
                    return new(MasterCiReadOutcome.InvalidResponse);

                var workflow = row.GetProperty("workflowDatabaseId").GetInt64();
                var branch = row.GetProperty("headBranch").GetString();
                var trigger = row.GetProperty("event").GetString();
                if (workflow <= 0 || string.IsNullOrEmpty(branch) || string.IsNullOrEmpty(trigger))
                    return new(MasterCiReadOutcome.InvalidResponse);
                if (workflow != _workflowId || branch != Branch || trigger != Trigger)
                    continue;

                var runId = row.GetProperty("databaseId").GetInt64();
                var number = row.GetProperty("number").GetInt64();
                var attempt = row.GetProperty("attempt").GetInt32();
                var sha = row.GetProperty("headSha").GetString()?.ToLowerInvariant();
                var status = row.GetProperty("status").GetString();
                var conclusion = row.GetProperty("conclusion").GetString();
                var time = row.GetProperty("updatedAt");
                if (runId <= 0 || number <= 0 || attempt <= 0 ||
                    sha is not { Length: 40 } || !sha.All(Uri.IsHexDigit) || sha.All(c => c == '0') ||
                    string.IsNullOrWhiteSpace(status) || conclusion is null ||
                    !time.TryGetDateTime(out var zonedTime) || zonedTime.Kind == DateTimeKind.Unspecified ||
                    !time.TryGetDateTimeOffset(out var updatedAt) || updatedAt == default)
                {
                    return new(MasterCiReadOutcome.InvalidResponse);
                }

                var identity = (number, sha);
                if (runsById.TryGetValue(runId, out var priorRun) && priorRun != identity ||
                    idsByRunNumber.TryGetValue(number, out var priorId) && priorId != runId)
                {
                    return new(MasterCiReadOutcome.InvalidResponse);
                }
                runsById[runId] = identity;
                idsByRunNumber[number] = runId;

                if (status != "completed" || conclusion.Length == 0)
                    continue;

                var attemptId = (runId, attempt);
                if (terminals.TryGetValue(attemptId, out var previous) && previous != conclusion)
                    return new(MasterCiReadOutcome.InvalidResponse);
                terminals[attemptId] = conclusion;

                MasterCiConclusion? verdict = conclusion switch
                {
                    "success" => MasterCiConclusion.Success,
                    "failure" => MasterCiConclusion.Failure,
                    "timed_out" => MasterCiConclusion.TimedOut,
                    "startup_failure" => MasterCiConclusion.StartupFailure,
                    _ => null
                };
                if (verdict is null)
                    continue;

                if (latest is null || (number, attempt, updatedAt).CompareTo((latest.RunNumber, latest.Attempt, latest.UpdatedAt)) > 0)
                {
                    var url = new Uri($"https://{_repository}/actions/runs/{runId.ToString(CultureInfo.InvariantCulture)}");
                    latest = new(runId, number, attempt, sha, verdict.Value, updatedAt, url);
                }
            }
            return latest is null ? new(MasterCiReadOutcome.NoConclusiveRun) : new(MasterCiReadOutcome.Observed, latest);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return new(MasterCiReadOutcome.InvalidResponse);
        }
    }

    private async Task<GhCapture> RunProcessAsync(ProcessStartInfo start, CancellationToken cancellationToken)
    {
        // The sweep calls serially. If a pipe outlasted cleanup, leave that attempt outstanding
        // until its reads have settled before allowing a later tick to start another child.
        if (_pendingProcessCleanup is { IsCompleted: false })
            return GhCapture.Unknown(MasterCiReadOutcome.ProcessUnavailable);
        _pendingProcessCleanup = null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var process = new Process { StartInfo = start };
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (!_startProcess(process))
                return GhCapture.Unknown(MasterCiReadOutcome.ProcessUnavailable);
        }
        finally
        {
            start.Environment.Remove("GH_TOKEN");
        }

        using var exitObservation = new CancellationTokenSource();
        var exit = ObserveExitAsync(process, exitObservation.Token);
        var refusal = new TaskCompletionSource<MasterCiReadOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var output = process.StandardOutput;
        using var error = process.StandardError;
        var stdout = DrainAsync(output.BaseStream, StdoutLimit, "stdout drain", refusal, deadline.Token);
        var stderr = DrainAsync(error.BaseStream, StderrLimit, "stderr drain", refusal, deadline.Token);
        var completion = Task.WhenAll(exit, stdout, stderr);
        try
        {
            process.StandardInput.Close();
            await Task.WhenAny(completion, refusal.Task).WaitAsync(deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (refusal.Task.IsCompletedSuccessfully)
                return GhCapture.Unknown(await refusal.Task);

            await completion;
            return new(process.ExitCode, await stdout, await stderr);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return GhCapture.Unknown(MasterCiReadOutcome.TimedOut);
        }
        finally
        {
            if (!completion.IsCompletedSuccessfully)
            {
                deadline.Cancel();
                await StopProcessAsync(process, completion, exit);
                await exitObservation.CancelAsync();
                if (!completion.IsCompleted)
                {
                    _pendingProcessCleanup = completion;
                    _ = completion.ContinueWith(static task => { _ = task.Exception; },
                        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }
    }

    private async Task ObserveExitAsync(Process process, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        finally
        {
            LogPhase("process exit", started);
        }
    }

    private async Task<ReadOnlyMemory<byte>> DrainAsync(Stream stream, int limit, string phase,
        TaskCompletionSource<MasterCiReadOutcome> refusal, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            var bytes = await ReadCappedAsync(stream, limit, cancellationToken);
            if (bytes is null)
                refusal.TrySetResult(MasterCiReadOutcome.Truncated);
            return bytes.GetValueOrDefault();
        }
        catch (IOException)
        {
            refusal.TrySetResult(MasterCiReadOutcome.ProcessUnavailable);
            return ReadOnlyMemory<byte>.Empty;
        }
        finally
        {
            LogPhase(phase, started);
        }
    }

    internal static async Task<ReadOnlyMemory<byte>?> ReadCappedAsync(Stream stream, int limit, CancellationToken cancellationToken)
    {
        var bytes = new byte[limit];
        var count = 0;
        while (count < limit)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken);
            if (read == 0)
                return bytes.AsMemory(0, count);
            count += read;
        }
        if (await stream.ReadAsync(new byte[1], cancellationToken) != 0)
            return null;
        return bytes.AsMemory();
    }

    private async Task StopProcessAsync(Process process, Task completion, Task exit)
    {
        var started = Stopwatch.GetTimestamp();
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            if (!process.HasExited)
                _killProcessTree(process);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException or NotSupportedException)
        {
            // Still join exit and drain within the cleanup allowance.
        }
        try
        {
            await completion.WaitAsync(cleanup.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or Win32Exception or InvalidOperationException)
        {
            // The read has already failed. Record whether exit was observed without exposing diagnostics.
        }
        _logger.LogDebug("Master CI process cleanup in {ElapsedMs} ms, exit observed {ExitObserved}",
            Stopwatch.GetElapsedTime(started).TotalMilliseconds, exit.IsCompletedSuccessfully);
    }

    private void LogPhase(string phase, long started) =>
        _logger.LogDebug("Master CI {Phase} in {ElapsedMs} ms", phase, Stopwatch.GetElapsedTime(started).TotalMilliseconds);

    internal sealed record GhCapture(int ExitCode, ReadOnlyMemory<byte> Stdout, ReadOnlyMemory<byte> Stderr,
        MasterCiReadOutcome? Refusal = null)
    {
        public static GhCapture Unknown(MasterCiReadOutcome refusal) => new(-1, default, default, refusal);
    }
}
