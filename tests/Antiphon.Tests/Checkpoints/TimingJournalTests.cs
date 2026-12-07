using System.Diagnostics;
using System.Net.Sockets;
using Antiphon.Checkpoints;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Checkpoints;

// CARD-1313 S4. The timing shard is a durable journal, not a test verdict.
// Replay and publication budgets run on a manual clock here, so these cases share the host with
// the parallel lanes; the process-global timing root variable stays with TestSetTimingTests.
[Category("Unit")]
public sealed class TimingJournalTests : CheckpointTestBase
{
    private readonly ControlledTimeProvider _clock = new();

    [Test]
    public async Task C1313_RootCustody()
    {
        Should.Throw<TimingRootException>(() => TimingJournal.RequireComponent("..")).Message.ShouldBe("path-component-refused");
        Should.Throw<TimingRootException>(() => TimingJournal.RequireComponent("a/b")).Message.ShouldBe("path-component-refused");
        Should.Throw<TimingRootException>(() => TimingJournal.Resolve(new TimingRootRequest
        {
            Explicit = Fresh("explicit"),
            RunId = "..",
            Attempt = "1",
        })).Message.ShouldBe("path-component-refused");

        var output = Fresh("output");
        Should.Throw<TimingRootException>(() => TimingJournal.Resolve(new TimingRootRequest
        {
            Explicit = Path.Combine(output, "timings"),
            Hosted = true,
            Output = output,
            Checkout = output,
            Cleanup = output,
            RunId = "run",
            Attempt = "1",
        })).Message.ShouldBe("root-outside-custody");

        var outside = Fresh("outside");
        TimingJournal.Resolve(new TimingRootRequest
        {
            Explicit = outside,
            Hosted = true,
            Output = output,
            Checkout = output,
            Cleanup = output,
            RunId = "run",
            Attempt = "1",
        }).ShouldBe(Path.GetFullPath(outside));

        var git = Fresh("git");
        TimingJournal.Resolve(new TimingRootRequest { GitCommonDirectory = git, RunId = "run", Attempt = "1" })
            .ShouldBe(Path.Combine(Path.GetFullPath(git), "antiphon", "test-timings"));
        TimingJournal.Resolve(new TimingRootRequest { Environment = outside, GitCommonDirectory = git, RunId = "run", Attempt = "1" })
            .ShouldBe(Path.GetFullPath(outside));

        var timing = Fresh("history");
        var owned = Fresh("owned-output");
        await TimingJournal.Open(timing).AppendAsync(Event("kept", "run-started", "run"));
        Directory.Delete(owned, recursive: true);
        TimingJournal.Read(timing).Events.Count.ShouldBe(1, "history-survives-output");
        var disposable = TimingJournal.DisposableOutputs(owned, timing);
        disposable.ToArray().ShouldBe(new[] { Path.GetFullPath(owned) });
        disposable.Contains(Path.GetFullPath(timing)).ShouldBeFalse("history-survives-output");
    }

    [Test]
    public async Task C1313_ReplayIdentity()
    {
        var root = Fresh("replay");
        var journal = TimingJournal.Open(root);
        var first = Event("same", "set-completed", "run");
        (await journal.AppendAsync(first)).Sequence.ShouldBe(1);
        var replay = await journal.AppendAsync(Event("same", "set-completed", "run"));
        replay.Idempotent.ShouldBeTrue("replay-once");
        TimingJournal.Read(root).Events.Count.ShouldBe(1, "replay-once");

        var conflict = await Should.ThrowAsync<TimingIntegrityException>(() => journal.AppendAsync(Event("same", "set-completed", "run", outcome: "failed")));
        conflict.Message.ShouldBe("event-conflict");

        var reopened = TimingJournal.Open(root);
        (await reopened.AppendAsync(Event("next", "set-completed", "run"))).Sequence.ShouldBe(2, "sequence-resumed");

        var left = Fresh("shard-a");
        var right = Fresh("shard-b");
        await TimingJournal.Open(left).AppendAsync(Event("left", "set-completed", "left"));
        await TimingJournal.Open(right).AppendAsync(Event("right", "set-completed", "right"));
        TimingJournal.Read(left, right).Events.Count.ShouldBe(2);

        var shared = Fresh("serialized");
        var gate = TimingJournal.Open(shared);
        var firstWrite = gate.AppendAsync(Event("a", "set-completed", "shared"));
        var secondWrite = gate.AppendAsync(Event("b", "set-completed", "shared"));
        await Task.WhenAll(firstWrite, secondWrite);
        var sequences = TimingJournal.Read(shared).Events.Select(item => item.Sequence).OrderBy(item => item).ToArray();
        sequences.ShouldBe([1, 2], "serialized-shard");
    }

    [Test]
    public async Task C1313_RecoveryHandoffs()
    {
        var spoolRoot = Fresh("spool");
        var spool = TimingJournal.Open(spoolRoot);
        spool.Fault = TimingFault.AfterSpoolBeforeAppend;
        var pending = Event("spooled", "set-completed", "run");
        var interrupted = await Should.ThrowAsync<TimingPersistenceException>(() => spool.AppendAsync(pending));
        interrupted.Message.ShouldContain("append-not-started");
        Directory.GetFiles(Path.Combine(spoolRoot, "spool"), "*.json").Length.ShouldBe(1, "recoverable-handoff");
        await spool.ImportSpoolAsync();
        TimingJournal.Read(spoolRoot).Events.Select(item => item.EventId).ToArray().ShouldBe(new[] { "spooled" }, "recoverable-handoff");

        var flushRoot = Fresh("flush");
        var flush = TimingJournal.Open(flushRoot);
        flush.Fault = TimingFault.AfterFlushBeforeAck;
        var acked = await Should.ThrowAsync<TimingPersistenceException>(() => flush.AppendAsync(Event("flushed", "run-started", "run")));
        acked.Message.ShouldContain("ack-not-returned");
        File.ReadAllText(Directory.GetFiles(flushRoot, "events.jsonl", SearchOption.AllDirectories).Single())
            .Contains("\"eventId\":\"flushed\"", StringComparison.Ordinal).ShouldBeTrue("flush-before-ack");

        var unfinished = Fresh("open");
        await TimingJournal.Open(unfinished).AppendAsync(Event("start-only", "run-started", "run"));
        TimingJournal.AttemptStatus(TimingJournal.Read(unfinished).Events).ShouldBe("unfinished", "unfinished-not-success");

        var faulted = Fresh("fault");
        var journal = TimingJournal.Open(faulted);
        journal.Fault = TimingFault.AfterFlushBeforeAck;
        var driver = new FakeDriver();
        driver.When(CheckpointFixtures.IsBuild, (_, _) => Task.FromResult(new DriverResult(0, "", "")));
        driver.When(CheckpointFixtures.IsRun, (request, _) =>
        {
            CheckpointFixtures.WriteResults(CheckpointFixtures.TrxFile(request), ("Antiphon.Tests.Sample.alpha", "Failed"));
            return Task.FromResult(new DriverResult(1, "", ""));
        });
        var working = Fresh("work");
        Directory.CreateDirectory(Path.Combine(working, "tests/Antiphon.Tests"));
        var result = await new RowRunner(driver, new FakePlatform()).RunAsync(new RowRequest
        {
            Name = "CP-fault",
            Project = "tests/Antiphon.Tests",
            OutputPath = "bin-ex/",
            Filter = "/*/*/Sample/*",
            ResultsDirectory = Fresh("results"),
            WorkingDirectory = working,
            MinExecuted = 1,
            Commit = new string('a', 40),
            TimingRoot = faulted,
            TimingJournal = journal,
        }, TextWriter.Null, CancellationToken.None);
        result.ExitCode.ShouldBe(ExitCodes.FailedTests, "persistence-not-test-outcome");
        result.State.ShouldBe("red");
    }

    [Test]
    public void C1313_TornTail()
    {
        var root = Fresh("torn");
        var dir = Path.Combine(root, "runs", "2026-10-16", "run", "1");
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, "events.jsonl");
        var good = System.Text.Json.JsonSerializer.Serialize(Event("whole", "set-completed", "run"), TimingJournal.Json);
        File.WriteAllText(path, good + "\n{\"eventKind\":");
        var torn = TimingJournal.Read(root);
        torn.Events.Count.ShouldBe(1);
        torn.TornTails.ShouldBe(1);
        torn.Warnings.ShouldContain("torn-tail");
        torn.CorruptLines.ShouldBeEmpty();

        File.WriteAllText(path, good + "\n{not-json}\n");
        var corrupt = TimingJournal.Read(root);
        corrupt.Events.Count.ShouldBe(1);
        corrupt.TornTails.ShouldBe(0);
        corrupt.CorruptLines.Count.ShouldBe(1, "corrupt-not-truncated");
    }

    [Test, ParallelLimiter<CheckpointToolSpawnLimit>]
    public async Task C2103_replay_reports_torn_stage_with_its_filename()
    {
        var root = Fresh("torn-stage");
        var journal = CheckpointBuildObservation.JournalRoot(root);
        var spool = Path.Combine(journal, "spool");
        var script = WriteJournalChild(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var producer = StartJournalChild(script, "stage", journal);
        string partial;
        try
        {
            do
            {
                await Task.Delay(25, deadline.Token);
                producer.HasExited.ShouldBeFalse("producer holds the partial stage open");
                partial = Directory.Exists(spool)
                    ? Directory.EnumerateFiles(spool).FirstOrDefault(path => new FileInfo(path).Length > 0) ?? ""
                    : "";
            } while (partial.Length == 0);
            partial.EndsWith(".tmp", StringComparison.Ordinal).ShouldBeTrue(
                "the finalized stage name stays absent during the write");
            Directory.GetFiles(spool, "*.json").ShouldBeEmpty();
        }
        finally
        {
            if (!producer.HasExited)
                producer.Kill(entireProcessTree: true);
            await producer.WaitForExitAsync(CancellationToken.None);
        }

        var read = await BuildObservationReplay.ReadAsync(root, deadline.Token, _clock);
        read.Events.ShouldBeEmpty();
        read.CoverageReason.ShouldBe("observation-torn-stage:" + Path.GetFileName(partial));

        // Retained evidence may have been produced by the original writer.
        const string legacy = "legacy-torn.json";
        File.Move(partial, Path.Combine(spool, legacy));
        read = await BuildObservationReplay.ReadAsync(root, deadline.Token, _clock);
        read.CoverageReason.ShouldBe("observation-invalid-stage:" + legacy);
    }

    [Test, ParallelLimiter<CheckpointToolSpawnLimit>]
    public async Task C2103_concurrent_recovery_counts_the_staged_event_once()
    {
        var root = Fresh("concurrent-recovery");
        var path = CheckpointBuildObservation.JournalRoot(root);
        var journal = TimingJournal.Open(path);
        journal.Fault = TimingFault.AfterSpoolBeforeAppend;
        await Should.ThrowAsync<TimingPersistenceException>(() => journal.AppendAsync(Event("pending", "fixture", "run")));
        var script = WriteJournalChild(root);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var first = StartJournalChild(script, "recover", path);
        using var second = StartJournalChild(script, "recover", path);
        try
        {
            while (!File.Exists(Path.Combine(root, "ready-" + first.Id)) ||
                   !File.Exists(Path.Combine(root, "ready-" + second.Id)))
                await Task.Delay(25, deadline.Token);
            File.WriteAllText(Path.Combine(root, "go"), "");
            await Task.WhenAll(first.WaitForExitAsync(deadline.Token), second.WaitForExitAsync(deadline.Token));
            foreach (var child in new[] { first, second })
                child.ExitCode.ShouldBe(0, await child.StandardError.ReadToEndAsync(deadline.Token));

            var read = TimingJournal.Read(path);
            read.CorruptLines.ShouldBeEmpty();
            read.Events.Select(item => item.EventId).ShouldBe(["pending"]);
            Directory.GetFiles(Path.Combine(path, "spool"), "*.json").ShouldBeEmpty();
            var files = Directory.GetFiles(Path.Combine(path, "runs"), "events.jsonl", SearchOption.AllDirectories);
            File.ReadAllLines(files.Single()).Length.ShouldBe(1, "physical journal line count before deduplication");
        }
        finally
        {
            foreach (var child in new[] { first, second })
            {
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }
    }

    [Test, ParallelLimiter<CheckpointToolSpawnLimit>]
    public async Task C2103_replay_refuses_special_stage_files_within_budget()
    {
        if (!OperatingSystem.IsLinux())
            return;

        var task = TempDir();
        var root = Directory.CreateDirectory(Path.Combine(task, "run")).FullName;
        var journal = CheckpointBuildObservation.JournalRoot(root);
        var spool = Directory.CreateDirectory(Path.Combine(journal, "spool")).FullName;
        var script = WriteJournalChild(task);

        async Task AssertRefusedAsync(string name)
        {
            using var child = StartJournalChild(script, "replay", root);
            try
            {
                using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                (await child.StandardOutput.ReadLineAsync(startup.Token)).ShouldBe("ready");
                using var replay = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                try
                {
                    await child.WaitForExitAsync(replay.Token);
                }
                catch (OperationCanceledException) when (replay.IsCancellationRequested)
                {
                    throw new ShouldAssertException($"Replay blocked on {name} past its two-second budget.");
                }
                child.ExitCode.ShouldBe(0, await child.StandardError.ReadToEndAsync());
                (await child.StandardOutput.ReadLineAsync()).ShouldBe("observation-invalid-stage:" + name);
            }
            finally
            {
                if (!child.HasExited)
                    child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync(CancellationToken.None);
            }
        }

        var fifo = Path.Combine(spool, "fifo.json");
        var start = new ProcessStartInfo("mkfifo") { UseShellExecute = false, ArgumentList = { fifo } };
        using (var child = Process.Start(start)!)
        {
            await child.WaitForExitAsync();
            child.ExitCode.ShouldBe(0);
        }
        try { await AssertRefusedAsync("fifo.json"); }
        finally { File.Delete(fifo); }

        var target = Path.Combine(task, "outside.json");
        File.WriteAllText(target, "outside the journal");
        var link = Path.Combine(spool, "link.json");
        File.CreateSymbolicLink(link, target);
        try { await AssertRefusedAsync("link.json"); }
        finally { File.Delete(link); }
        File.ReadAllText(target).ShouldBe("outside the journal");

        var socketPath = Path.Combine(task, "socket");
        var stagedSocket = Path.Combine(spool, "socket.json");
        using (var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            socket.Bind(new UnixDomainSocketEndPoint(socketPath));
            File.Move(socketPath, stagedSocket);
            try { await AssertRefusedAsync("socket.json"); }
            finally { File.Delete(stagedSocket); }
        }

        Directory.CreateDirectory(Path.Combine(spool, "directory.json"));
        await AssertRefusedAsync("directory.json");
    }

    private static string WriteJournalChild(string root)
    {
        var script = Path.Combine(root, "journal-child.ps1");
        File.WriteAllText(script, """
            param([string]$assembly, [string]$mode, [string]$journalRoot)
            $ErrorActionPreference = 'Stop'
            [void][Reflection.Assembly]::LoadFrom($assembly)
            $journal = [Antiphon.Checkpoints.TimingJournal]::Open($journalRoot)
            if ($mode -eq 'replay') {
                $flags = [Reflection.BindingFlags]'NonPublic,Static'
                $method = $journal.GetType().Assembly.GetType('Antiphon.Checkpoints.BuildObservationReplay').GetMethod('ReadAsync', $flags)
                [Console]::WriteLine('ready')
                $result = $method.Invoke($null, @($journalRoot, [Threading.CancellationToken]::None, $null)).GetAwaiter().GetResult()
                [Console]::WriteLine($result.CoverageReason)
                exit 0
            }
            if ($mode -eq 'stage') {
                $inputPath = [Linq.Expressions.Expression]::Parameter([string], 'path')
                $blocked = [Linq.Expressions.Expression]::Constant([Threading.Tasks.Task]::Delay(30000), [Threading.Tasks.Task])
                $journal.AfterPartialStage = [Linq.Expressions.Expression]::Lambda(
                    [Func[string,Threading.Tasks.Task]], $blocked, [Linq.Expressions.ParameterExpression[]]@($inputPath)).Compile()
                $event = [Antiphon.Checkpoints.TimingEvent]::new()
                $event.EventId = 'partial'
                $event.RunId = 'run'
                $event.EventKind = 'build-observed'
                [void]$journal.AppendAsync($event, [Threading.CancellationToken]::None).GetAwaiter().GetResult()
                exit 0
            }
            $root = Split-Path $journalRoot
            [IO.File]::WriteAllText((Join-Path $root "ready-$PID"), '')
            while (!(Test-Path (Join-Path $root 'go'))) { Start-Sleep -Milliseconds 25 }
            [void]$journal.ImportSpoolAsync([Threading.CancellationToken]::None).GetAwaiter().GetResult()
            """);
        return script;
    }

    private static Process StartJournalChild(string script, string mode, string journalRoot)
    {
        var start = new ProcessStartInfo("pwsh")
        {
            WorkingDirectory = Path.GetDirectoryName(script)!,
            UseShellExecute = false,
            RedirectStandardError = true,
            RedirectStandardOutput = mode == "replay",
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", script,
                     typeof(TimingJournal).Assembly.Location, mode, journalRoot })
            start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    [Test]
    public async Task C2103_replay_reports_unpublished_batch_tail()
    {
        var root = Fresh("batch-tail");
        var observation = new CheckpointBuildObservation(root, "run", null, null, _clock);
        foreach (var build in new[] { "first", "second" })
            observation.Complete(observation.Begin("grouped-producer", build, "sample", SourceObservation.Unknown("fixture")),
                "ok", "verified");
        await observation.PublishAsync(path =>
        {
            var journal = TimingJournal.Open(path);
            journal.AfterSequenceAssigned = () =>
            {
                journal.Fault = TimingFault.BeforeSpool;
                return Task.CompletedTask;
            };
            return journal;
        }, TextWriter.Null.WriteLine);
        var read = await BuildObservationReplay.ReadAsync(root, CancellationToken.None, _clock);
        read.Events.Select(item => item.ProducingBuildId).ShouldBe(["first"]);
        read.CoverageReason.ShouldBe("observation-batch-incomplete");
    }

    [Test]
    public async Task C2103_replay_bounds_the_whole_task_root()
    {
        var task = Fresh("task");
        string? run = null;
        for (var i = 0; i < 17; i++)
        {
            run = Directory.CreateDirectory(Path.Combine(task, $"run-{i}")).FullName;
            await TimingJournal.Open(CheckpointBuildObservation.JournalRoot(run))
                .AppendAsync(Event($"existing-{i}", "build-observed", $"run-{i}"));
        }
        var read = await BuildObservationReplay.ReadAsync(run!, CancellationToken.None, _clock);
        read.CoverageReason.ShouldBe("observation-read-bound-exceeded");
    }

    [Test]
    public async Task C2103_over_budget_recovery_leaves_shards_and_stages_unchanged()
    {
        var root = Fresh("shard-reservation");
        var journal = CheckpointBuildObservation.JournalRoot(root);
        var existing = Event("existing", "build-observed", "run");
        await TimingJournal.Open(journal).AppendAsync(existing);
        var before = Directory.GetFiles(journal, "events.jsonl", SearchOption.AllDirectories).Single();
        var beforeBytes = File.ReadAllBytes(before);
        var spool = Path.Combine(journal, "spool");
        for (var day = 0; day <= BuildObservationReplay.TaskShardLimit; day++)
        {
            var pending = Event($"pending-{day}", "build-observed", "run");
            pending.StartedAt = existing.StartedAt!.Value.AddDays(day + 1);
            WriteStage(spool, pending);
        }
        var read = await BuildObservationReplay.ReadAsync(root, CancellationToken.None, _clock);
        Directory.GetFiles(journal, "events.jsonl", SearchOption.AllDirectories).ShouldBe([before]);
        File.ReadAllBytes(before).ShouldBe(beforeBytes);
        Directory.GetFiles(spool, "*.json").Length.ShouldBe(BuildObservationReplay.TaskShardLimit + 1);
        read.CoverageReason.ShouldBe("observation-read-bound-exceeded");

        root = Fresh("byte-reservation");
        journal = CheckpointBuildObservation.JournalRoot(root);
        spool = Directory.CreateDirectory(Path.Combine(journal, "spool")).FullName;
        var stagedBytes = WriteStage(spool, Event("pending", "build-observed", "run"));
        using (var filler = File.Create(Path.Combine(journal, "filler.bin")))
            filler.SetLength(BuildObservationReplay.TaskShardLimit * CheckpointBuildObservation.ByteLimit - stagedBytes);
        read = await BuildObservationReplay.ReadAsync(root, CancellationToken.None, _clock);
        Directory.GetFiles(journal, "events.jsonl", SearchOption.AllDirectories).ShouldBeEmpty();
        Directory.GetFiles(spool, "*.json").Length.ShouldBe(1);
        read.CoverageReason.ShouldBe("observation-read-bound-exceeded");
    }

    private static int WriteStage(string spool, TimingEvent pending)
    {
        pending.SchemaVersion = TimingJournal.SchemaVersion;
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(pending, TimingJournal.Json);
        File.WriteAllBytes(Path.Combine(spool, pending.EventId + ".json"), bytes);
        return bytes.Length;
    }

    private string Fresh(string name)
    {
        var path = Path.Combine(TempDir(), name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static TimingEvent Event(string id, string kind, string run, string outcome = "passed") => new()
    {
        EventId = id,
        EventKind = kind,
        RunId = run,
        Attempt = 1,
        SetKind = kind == "run-started" ? "run" : "checkpoint-row",
        SetId = "CP-1",
        Producer = "tool",
        Outcome = outcome,
        StartedAt = new DateTimeOffset(2026, 10, 16, 0, 0, 0, TimeSpan.Zero),
    };
}
