using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Infrastructure.GitHub;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;
using TUnit.Core.Interfaces;
using GhCapture = Antiphon.Server.Infrastructure.GitHub.GhMasterCiRunReader.GhCapture;
using Win32Exception = System.ComponentModel.Win32Exception;

namespace Antiphon.Tests.Application;

[Category("Integration")]
public sealed class MasterCiRunReaderTests
{
    private const string Token = "fake-actions-read-token";
    private const string Repo = "github.com/acme/antiphon";
    private const string HeadSha = "0123456789abcdef0123456789abcdef01234567";
    private const long RunId = 12345678901;
    private const long WorkflowId = 71;

    [Test]
    public async Task Completed_master_failure_yields_a_typed_observation()
    {
        using var fixture = new CredentialFile();
        var calls = 0;
        var reader = fixture.Reader((request, _) =>
        {
            calls++;
            request.FileName.ShouldBe("gh");
            request.UseShellExecute.ShouldBeFalse();
            request.RedirectStandardInput.ShouldBeTrue();
            request.RedirectStandardOutput.ShouldBeTrue();
            request.RedirectStandardError.ShouldBeTrue();
            request.Arguments.ShouldBeEmpty();
            request.ArgumentList.Take(2).ShouldBe(new[] { "run", "list" });
            var options = request.ArgumentList.Skip(2).Chunk(2).ToDictionary(pair => pair[0], pair => pair[1]);
            options.Count.ShouldBe(6);
            options["--repo"].ShouldBe(Repo);
            options["--workflow"].ShouldBe("71");
            options["--branch"].ShouldBe("master");
            options["--event"].ShouldBe("push");
            options["--limit"].ShouldBe("20");
            options["--json"].Split(',').ShouldBe(new[]
            {
                "workflowDatabaseId", "databaseId", "number", "attempt", "headBranch",
                "headSha", "event", "status", "conclusion", "updatedAt"
            }, ignoreOrder: true);
            request.ArgumentList.ShouldNotContain(Token);
            request.Environment.Where(pair => pair.Value == Token).Select(pair => pair.Key)
                .ShouldBe(new[] { "GH_TOKEN" });
            request.Environment["GH_HOST"].ShouldBe("github.com");
            request.Environment["GH_PROMPT_DISABLED"].ShouldBe("1");
            request.Environment["GH_PAGER"].ShouldBe("cat");
            request.Environment["GH_NO_UPDATE_NOTIFIER"].ShouldBe("1");
            request.Environment["GH_TELEMETRY"].ShouldBe("0");
            request.Environment.ShouldNotContainKey("GH_DEBUG");
            return Task.FromResult(Response(Run()));
        });

        var result = await reader.ReadAsync(CancellationToken.None);

        result.Outcome.ShouldBe(MasterCiReadOutcome.Observed);
        result.Run.ShouldBe(new MasterCiRun(RunId, 19, 2, HeadSha, MasterCiConclusion.Failure,
            new DateTimeOffset(2026, 12, 2, 10, 11, 12, TimeSpan.Zero),
            new Uri("https://github.com/acme/antiphon/actions/runs/12345678901")));
        calls.ShouldBe(1);
    }

    [Test]
    [Arguments(72L, "master", "push")]
    [Arguments(71L, "feat/other", "push")]
    [Arguments(71L, "master", "workflow_dispatch")]
    public async Task Wrong_workflow_branch_or_trigger_is_excluded(long workflow, string branch, string trigger)
    {
        using var fixture = new CredentialFile();
        var reader = fixture.Reader(Response(Run(workflow: workflow, branch: branch, trigger: trigger)));

        var result = await reader.ReadAsync(CancellationToken.None);

        result.ShouldBe(new MasterCiReadResult(MasterCiReadOutcome.NoConclusiveRun));
    }

    [Test]
    public async Task Run_number_wins_across_runs_and_attempt_wins_within_one_run()
    {
        using var fixture = new CredentialFile();
        var reader = fixture.Reader(Response(
            Run(id: RunId + 2, number: 21, status: "in_progress", conclusion: ""),
            Run(id: RunId + 1, number: 20, attempt: 1),
            Run(attempt: 99, updatedAt: "2026-12-02T12:30:00Z"),
            Run(id: RunId + 1, number: 20, attempt: 2, conclusion: "success"),
            Run(id: RunId + 3, number: 22, trigger: "workflow_dispatch")));

        var result = await reader.ReadAsync(CancellationToken.None);

        result.Outcome.ShouldBe(MasterCiReadOutcome.Observed);
        var run = result.Run.ShouldNotBeNull();
        run.RunId.ShouldBe(RunId + 1);
        run.RunNumber.ShouldBe(20);
        run.Attempt.ShouldBe(2);
        run.Conclusion.ShouldBe(MasterCiConclusion.Success);
    }

    [Test]
    [Arguments("success", MasterCiConclusion.Success)]
    [Arguments("failure", MasterCiConclusion.Failure)]
    [Arguments("timed_out", MasterCiConclusion.TimedOut)]
    [Arguments("startup_failure", MasterCiConclusion.StartupFailure)]
    public async Task Known_completed_conclusions_are_typed(string conclusion, MasterCiConclusion expected)
    {
        using var fixture = new CredentialFile();
        var reader = fixture.Reader(Response(Run(conclusion: conclusion)));

        var result = await reader.ReadAsync(CancellationToken.None);

        result.Outcome.ShouldBe(MasterCiReadOutcome.Observed);
        result.Run.ShouldNotBeNull().Conclusion.ShouldBe(expected);
    }

    [Test]
    public async Task Empty_and_inconclusive_windows_supply_no_observation()
    {
        using var fixture = new CredentialFile();
        var empty = fixture.Reader(Response());
        var inconclusive = fixture.Reader(Response(
            Run(attempt: 1, status: "queued", conclusion: ""),
            Run(attempt: 2, status: "in_progress", conclusion: ""),
            Run(attempt: 3, conclusion: "cancelled"),
            Run(attempt: 4, conclusion: "skipped"),
            Run(attempt: 5, conclusion: "neutral"),
            Run(attempt: 6, conclusion: "unrecognized")));

        (await empty.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.NoConclusiveRun));
        (await inconclusive.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.NoConclusiveRun));
    }

    [Test]
    public async Task Malformed_or_oversized_window_supplies_no_partial_observation()
    {
        using var fixture = new CredentialFile();
        var valid = Run();
        var invalid = new[]
        {
            "[", "{}", "[null]",
            "[" + valid + ",{\"unexpected\":true}]",
            "[" + Run(id: 0) + "]",
            "[" + valid + "," + Run(id: 0, branch: "feat/other") + "]",
            "[" + Run(number: 0) + "]",
            "[" + Run(attempt: 0) + "]",
            "[" + Run(sha: "invalid") + "]",
            "[" + Run(updatedAt: "2026-12-02T10:11:12") + "]",
            "[" + valid.Replace("\"number\":19", "\"databaseId\":42", StringComparison.Ordinal) + "]",
            "[" + string.Join(',', Enumerable.Repeat(valid, 21)) + "]"
        };

        foreach (var payload in invalid)
        {
            var reader = fixture.Reader(new GhCapture(0, Encoding.UTF8.GetBytes(payload), default));
            (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.InvalidResponse));
        }
    }

    [Test]
    public async Task Inconsistent_run_identity_or_terminal_attempt_rejects_the_window()
    {
        using var fixture = new CredentialFile();
        var alternates = new[]
        {
            Run(number: 20),
            Run(id: RunId + 1),
            Run(sha: new string('a', 40)),
            Run(conclusion: "success")
        };

        foreach (var alternate in alternates)
        {
            var reader = fixture.Reader(Response(Run(), alternate));
            (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.InvalidResponse));
        }
    }

    [Test]
    public async Task Conflicting_run_identity_on_another_branch_rejects_master_success()
    {
        using var fixture = new CredentialFile();
        var reader = fixture.Reader(Response(Run(conclusion: "success"), Run(branch: "feat/other")));

        (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.InvalidResponse));
    }

    [Test]
    public async Task Conflicting_run_number_on_another_branch_rejects_master_success()
    {
        using var fixture = new CredentialFile();
        var reader = fixture.Reader(Response(Run(conclusion: "success"), Run(id: RunId + 1, branch: "feat/other")));

        var result = await reader.ReadAsync(CancellationToken.None);

        result.Outcome.ShouldBe(MasterCiReadOutcome.InvalidResponse);
        result.Run.ShouldBeNull();
    }

    [Test]
    public async Task Different_workflows_can_reuse_a_run_number()
    {
        using var fixture = new CredentialFile();
        var reader = fixture.Reader(Response(Run(id: RunId + 1, workflow: WorkflowId + 1), Run(conclusion: "success")));

        var result = await reader.ReadAsync(CancellationToken.None);

        result.Outcome.ShouldBe(MasterCiReadOutcome.Observed);
        var run = result.Run.ShouldNotBeNull();
        run.RunId.ShouldBe(RunId);
        run.Conclusion.ShouldBe(MasterCiConclusion.Success);
    }

    [Test]
    public async Task Missing_empty_and_invalid_token_files_never_start_gh()
    {
        using var fixture = new CredentialFile();
        File.Delete(fixture.Path);
        var calls = 0;
        var reader = fixture.Reader((_, _) =>
        {
            calls++;
            return Task.FromResult(Response(Run()));
        });

        (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.CredentialUnavailable));
        File.WriteAllText(fixture.Path, " \r\n");
        (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.CredentialUnavailable));
        File.WriteAllText(fixture.Path, "fake-token\0invalid");
        (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.CredentialUnavailable));
        calls.ShouldBe(0);
    }

    [Test]
    public async Task The_child_credential_is_read_again_after_rotation()
    {
        using var fixture = new CredentialFile();
        var childTokens = new List<string?>();
        var reader = fixture.Reader((request, _) =>
        {
            childTokens.Add(request.Environment["GH_TOKEN"]);
            return Task.FromResult(Response());
        });

        (await reader.ReadAsync(CancellationToken.None)).Outcome.ShouldBe(MasterCiReadOutcome.NoConclusiveRun);
        File.WriteAllText(fixture.Path, "rotated-fake-actions-token\r\n");
        (await reader.ReadAsync(CancellationToken.None)).Outcome.ShouldBe(MasterCiReadOutcome.NoConclusiveRun);

        childTokens.ShouldBe(new[] { Token, "rotated-fake-actions-token" });
    }

    [Test]
    [Arguments("https://github.com/acme/antiphon", 71L)]
    [Arguments("github.example/acme/antiphon", 71L)]
    [Arguments("github.com/acme/..", 71L)]
    [Arguments(Repo, 0L)]
    public async Task Invalid_target_never_starts_gh(string repository, long workflow)
    {
        using var fixture = new CredentialFile();
        var calls = 0;
        var reader = fixture.Reader((_, _) =>
        {
            calls++;
            return Task.FromResult(Response());
        }, repository: repository, workflow: workflow);

        (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.InvalidTarget));
        calls.ShouldBe(0);
    }

    [Test]
    [Arguments("HTTP 429", MasterCiReadOutcome.RateLimited)]
    [Arguments("HTTP 403", MasterCiReadOutcome.RateLimited)]
    [Arguments("API rate limit exceeded", MasterCiReadOutcome.RateLimited)]
    [Arguments("HTTP 401", MasterCiReadOutcome.CommandFailed)]
    public async Task Cli_refusal_is_typed_and_only_the_outcome_reaches_logs(string diagnostic, MasterCiReadOutcome expected)
    {
        using var fixture = new CredentialFile();
        var logger = new RecordingLogger();
        var response = Response(Run()) with { ExitCode = 1, Stderr = Encoding.UTF8.GetBytes(diagnostic + " " + Token) };
        var reader = fixture.Reader((_, _) => Task.FromResult(response), logger);

        (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(expected));

        var log = string.Join('\n', logger.Messages);
        log.ShouldContain(expected.ToString());
        log.ShouldNotContain(diagnostic);
        log.ShouldNotContain(Token);
    }

    [Test]
    public async Task Timeout_start_failure_and_truncation_supply_no_observation()
    {
        using var fixture = new CredentialFile();
        var good = Response(Run());
        var outcomes = new[]
        {
            (GhCapture.Unknown(MasterCiReadOutcome.TimedOut), MasterCiReadOutcome.TimedOut),
            (good with { Stdout = new byte[64 * 1024 + 1] }, MasterCiReadOutcome.Truncated),
            (good with { Stderr = new byte[4 * 1024 + 1] }, MasterCiReadOutcome.Truncated)
        };

        foreach (var (capture, expected) in outcomes)
        {
            var reader = fixture.Reader(capture);
            (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(expected));
        }

        var cannotStart = fixture.Reader((_, _) => throw new System.ComponentModel.Win32Exception());
        (await cannotStart.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.ProcessUnavailable));
    }

    [Test]
    public async Task Bounded_capture_requires_eof_even_at_the_exact_byte_limit()
    {
        using var exact = new MemoryStream(new byte[4096]);
        using var overflow = new MemoryStream(new byte[4097]);

        var complete = await GhMasterCiRunReader.ReadCappedAsync(exact, 4096, CancellationToken.None);
        complete.GetValueOrDefault().Length.ShouldBe(4096);
        (await GhMasterCiRunReader.ReadCappedAsync(overflow, 4096, CancellationToken.None)).ShouldBeNull();
    }

    [Test]
    public async Task Cancellation_waits_for_the_process_boundary_to_finish_cleanup()
    {
        using var fixture = new CredentialFile();
        using var caller = new CancellationTokenSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleaned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = fixture.Reader(async (_, cancellationToken) =>
        {
            using var registration = cancellationToken.Register(() => cancelled.TrySetResult());
            entered.SetResult();
            await cleaned.Task;
            cancellationToken.ThrowIfCancellationRequested();
            return Response(Run());
        });

        var read = reader.ReadAsync(caller.Token);
        try
        {
            (await Task.WhenAny(entered.Task, read)).ShouldBeSameAs(entered.Task);
            await caller.CancelAsync();
            (await Task.WhenAny(cancelled.Task, read)).ShouldBeSameAs(cancelled.Task);
            read.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            cleaned.TrySetResult();
        }

        await Should.ThrowAsync<OperationCanceledException>(async () => await read);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Failed_tree_termination_keeps_the_live_child_owned_across_polls(bool partialKill)
    {
        using var fixture = new CredentialFile();
        Process? child = null;
        var launches = 0;
        var kills = 0;
        var reader = new GhMasterCiRunReader("pwsh", Repo, WorkflowId, fixture.Path,
            NullLogger<GhMasterCiRunReader>.Instance, run: null, startProcess: process =>
            {
                var firstLaunch = ++launches == 1;
                process.StartInfo.ArgumentList.Clear();
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command" })
                    process.StartInfo.ArgumentList.Add(arg);
                process.StartInfo.ArgumentList.Add(firstLaunch
                    ? "[Console]::Error.Write('x' * 4097); [Console]::Out.Write('x' * 65537); Start-Sleep -Seconds 30"
                    : "exit 0");
                if (!process.Start())
                    return false;
                if (firstLaunch)
                    child = Process.GetProcessById(process.Id);
                return true;
            }, killProcessTree: _ =>
            {
                kills++;
                var denied = new Win32Exception(5);
                throw partialKill ? new AggregateException(denied) : denied;
            });

        try
        {
            (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.Truncated));
            kills.ShouldBe(1);
            child.ShouldNotBeNull().HasExited.ShouldBeFalse();
            (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.ProcessUnavailable));
            launches.ShouldBe(1);
        }
        finally
        {
            if (child is not null)
            {
                using (child)
                {
                    if (!child.HasExited)
                        child.Kill(entireProcessTree: true);
                    await child.WaitForExitAsync();
                }
            }
        }
    }

    [Test]
    [ParallelLimiter<ProcessSpawnLimit>]
    public async Task Confirmed_child_exit_after_observer_fault_reopens_polling()
    {
        using var fixture = new CredentialFile();
        var launches = 0;
        Process? firstChild = null;
        var firstExitConfirmed = false;
        var logger = new RecordingLogger(message =>
        {
            if (message.StartsWith("Master CI process exit in", StringComparison.Ordinal) && !firstExitConfirmed)
            {
                firstExitConfirmed = firstChild!.HasExited;
                throw new InvalidOperationException("Injected failure in the exit observer");
            }
        });
        var reader = new GhMasterCiRunReader("pwsh", Repo, WorkflowId, fixture.Path, logger, run: null,
            startProcess: process =>
            {
                if (++launches == 1)
                    firstChild = process;
                process.StartInfo.ArgumentList.Clear();
                foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::Out.Write('[]')" })
                    process.StartInfo.ArgumentList.Add(arg);
                return process.Start();
            });

        (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.ProcessUnavailable));
        firstExitConfirmed.ShouldBeTrue();
        (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.NoConclusiveRun));
        launches.ShouldBe(2);
    }

    [Test]
    public async Task Cancellation_returns_while_a_blocked_launch_stays_owned()
    {
        using var fixture = new CredentialFile();
        using var caller = new CancellationTokenSource();
        var launchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLaunch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var launches = 0;
        var reader = new GhMasterCiRunReader("gh", Repo, WorkflowId, fixture.Path,
            NullLogger<GhMasterCiRunReader>.Instance, run: null, startProcess: _ =>
            {
                if (Interlocked.Increment(ref launches) == 1)
                {
                    launchEntered.SetResult();
                    releaseLaunch.Task.GetAwaiter().GetResult();
                }
                return false;
            });

        var read = Task.Run(() => reader.ReadAsync(caller.Token));
        try
        {
            await launchEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await caller.CancelAsync();
            await Should.ThrowAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5)));
            (await reader.ReadAsync(CancellationToken.None)).ShouldBe(new(MasterCiReadOutcome.ProcessUnavailable));
            Volatile.Read(ref launches).ShouldBe(1);
        }
        finally
        {
            releaseLaunch.TrySetResult();
        }
    }

    private static string Run(long id = RunId, long number = 19, int attempt = 2, long workflow = WorkflowId,
        string branch = "master", string trigger = "push", string status = "completed", string conclusion = "failure",
        string sha = HeadSha, string updatedAt = "2026-12-02T10:11:12Z") =>
        JsonSerializer.Serialize(new
        {
            workflowDatabaseId = workflow, databaseId = id, number, attempt, headBranch = branch,
            headSha = sha, @event = trigger, status, conclusion, updatedAt
        });

    private static GhCapture Response(params string[] runs) =>
        new(0, Encoding.UTF8.GetBytes("[" + string.Join(',', runs) + "]"), default);

    private sealed class CredentialFile : IDisposable
    {
        public CredentialFile()
        {
            Path = System.IO.Path.GetTempFileName();
            File.WriteAllText(Path, Token + "\n");
        }

        public string Path { get; }

        public GhMasterCiRunReader Reader(GhCapture capture) => Reader((_, _) => Task.FromResult(capture));

        public GhMasterCiRunReader Reader(Func<ProcessStartInfo, CancellationToken, Task<GhCapture>> run,
            ILogger<GhMasterCiRunReader>? logger = null, string repository = Repo, long workflow = WorkflowId) =>
            new("gh", repository, workflow, Path, logger ?? NullLogger<GhMasterCiRunReader>.Instance, run);

        public void Dispose() => File.Delete(Path);
    }

    private sealed class RecordingLogger(Action<string>? onMessage = null) : ILogger<GhMasterCiRunReader>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception) + exception;
            lock (Messages)
                Messages.Add(message);
            onMessage?.Invoke(message);
        }
    }
}

public sealed class ProcessSpawnLimit : IParallelLimit
{
    public int Limit => 1;
}
