using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.Tests.Application;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// Integration: the transcript-pump lambda names TestDbFixture.CreateDbContextOptions, so Unit would start PostgreSQL.
[Category("Integration")]
public sealed class LiveFixtureTextTests
{
    [Test]
    public async Task Transcript_pump_propagates_permanent_io_errors(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var path = Path.Combine(Path.GetTempPath(), new string('x', 1024));

        var error = await Should.ThrowAsync<IOException>(() =>
            SessionQueueTranscriptPump.RunAsync(path, Guid.NewGuid(), deadline.Token));

        error.ShouldNotBeOfType<FileNotFoundException>();
        LiveFixtureText.IsTransientReadError(error).ShouldBeFalse();
        deadline.IsCancellationRequested.ShouldBeFalse();
    }

    [Test]
    public async Task Negative_transcript_receipt_rejects_a_directory()
    {
        var root = Directory.CreateTempSubdirectory("transcript-receipt-");
        try
        {
            (await SessionQueueTranscriptPump.FileUserPromptsAsync(Path.Combine(root.FullName, "pending.jsonl"))).ShouldBeEmpty();
            await Should.ThrowAsync<UnauthorizedAccessException>(async () =>
                (await SessionQueueTranscriptPump.FileUserPromptsAsync(root.FullName)).ShouldBeEmpty());
        }
        finally { root.Delete(); }
    }

    [Test]
    public async Task Ready_observer_propagates_permanent_read_errors(CancellationToken cancellationToken)
    {
        using var process = Process.GetCurrentProcess();
        var root = Directory.CreateTempSubdirectory("ready-observer-");
        try
        {
            var path = Directory.CreateDirectory(Path.Combine(root.FullName, "not-a-file")).FullName;
            await Should.ThrowAsync<UnauthorizedAccessException>(() =>
                CrashWorkerProcess.ObserveAsync(process, path, "ready", cancellationToken, Task.CompletedTask));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task Grok_boundary_snapshot_retries_partial_tail_and_surfaces_malformed_complete_row(
        CancellationToken cancellationToken)
    {
        var root = Directory.CreateTempSubdirectory("grok-boundary-");
        try
        {
            var path = Path.Combine(root.FullName, "updates.jsonl");
            await File.WriteAllTextAsync(path, """{"params":{"update":{"sessionUpdate":"auto_compact_completed"},"_meta":{"eventId":"real-boundary","agentTimestampMs":123}""", cancellationToken);
            (await GrokRulesCompactionAcceptanceTests.NativeBoundariesAsync(root.FullName, cancellationToken))
                .ShouldBeEmpty();

            await File.AppendAllTextAsync(path, "}}\n", cancellationToken);
            var boundaries = await GrokRulesCompactionAcceptanceTests.NativeBoundariesAsync(root.FullName, cancellationToken);
            boundaries.ShouldHaveSingleItem().Id.ShouldBe("real-boundary");

            await File.AppendAllTextAsync(path, "{bad}\n", cancellationToken);
            await Should.ThrowAsync<JsonException>(() =>
                GrokRulesCompactionAcceptanceTests.NativeBoundariesAsync(root.FullName, cancellationToken));
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    public async Task Ready_observer_retries_contention_after_the_last_file_event(CancellationToken cancellationToken)
    {
        using var process = Process.GetCurrentProcess();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, $$"""{"cut":"ready","worker":{{process.Id}}}""", cancellationToken);
            Task<CrashWorkerProcess.ReadyView> observation;
            using (File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                observation = CrashWorkerProcess.ObserveAsync(process, path, "ready", deadline.Token);
                await Task.Delay(TimeSpan.FromMilliseconds(225), cancellationToken);
                observation.IsCompleted.ShouldBeFalse();
            }

            var ready = await observation;
            ready.Outcome.ShouldBe("accepted");
            ready.Pid.ShouldBe(process.Id);
            ready.Error.ShouldBeNull();
        }
        finally { File.Delete(path); }
    }

    [Test]
    public async Task Published_marker_waits_for_content_after_transient_open_failures(CancellationToken cancellationToken)
    {
        var attempts = 0;
        var observed = await LiveFixtureText.ReadPublishedAsync("synthetic-marker", (_, share) =>
        {
            share.ShouldBe(FileShare.ReadWrite | FileShare.Delete);
            return ++attempts switch
            {
                1 => new MemoryStream(),
                2 => throw new FileNotFoundException(),
                3 => throw new IOException("simulated sharing violation", unchecked((int)0x80070020)),
                _ => new MemoryStream(Encoding.UTF8.GetBytes("12345")),
            };
        }, cancellationToken);

        observed.ShouldBe("12345");
        attempts.ShouldBe(4);
    }

    [Test]
    [Arguments("")]
    [Arguments("dispatch-")]
    [Arguments("dispatch-ready")]
    public async Task Barrier_reader_shares_an_existing_writer_and_preserves_partial_text(string text)
    {
        var observed = await LiveFixtureText.ReadAsync("synthetic-barrier", (_, share) =>
        {
            // Model Windows' reciprocal sharing check without opening a native handle.
            if ((share & FileShare.Write) == 0)
                throw new IOException("sharing violation: the existing barrier handle has write access");
            return new MemoryStream(Encoding.UTF8.GetBytes(text));
        });
        observed.ShouldBe(text, "the polling caller, not the reader, decides whether the barrier is complete");
    }
}
