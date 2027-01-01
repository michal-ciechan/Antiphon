using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Antiphon.Server.Infrastructure.Review;
using Antiphon.SessionRunner.Contracts;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewCliTranscriptTests
{
    [Test]
    public async Task Partial_and_final_artifacts_mask_environment_keys_and_command_output()
    {
        var store = new MemoryStore();
        var transcript = new ReviewCliTranscript(store, default, 1, TimeProvider.System);
        await transcript.CaptureAsync("""{"type":"assistant","env":{"ANTIPHON_TASK_TOKEN":"sample-a"},"text":"PATH=here\nSERVICE_TOKEN=sample-b","code":"let next_token = tokens[0];"}""");
        var partial = store.Snapshot;
        await transcript.FinishAsync("completed", CancellationToken.None);
        foreach (var snapshot in new[] { partial, store.Snapshot })
        {
            var entry = JsonNode.Parse(snapshot.Split('\n')[1])!;
            entry["env"]!["ANTIPHON_TASK_TOKEN"]!.GetValue<string>().ShouldBe("***");
            entry["text"]!.GetValue<string>().ShouldBe("PATH=here\nSERVICE_TOKEN=***");
            entry["code"]!.GetValue<string>().ShouldBe("let next_token = tokens[0];");
        }
    }

    [Test]
    public async Task Truncated_snapshot_keeps_the_opening_latest_events_and_bounded_tool_summaries()
    {
        var store = new MemoryStore();
        var transcript = new ReviewCliTranscript(store, default, 1, TimeProvider.System);
        await transcript.CaptureAsync("""{"type":"thread.started","thread_id":"01a21d07-2f88-7e43-ae73-9e82362e42a1"}""");
        store.Snapshot.ShouldContain("\"status\":\"partial\"");
        await transcript.CaptureAsync("""{"type":"assistant","message":{"content":[{"type":"tool_use","input":{"token":"fixture-secret"}}]}}""");
        await transcript.CaptureAsync("""{"type":"item.started","item":{"type":"command_execution"}}""");
        for (var i = 0; i < 24; i++)
            await transcript.CaptureAsync("""{"type":"item.started","item":{"type":"mcp_tool_call"}}""");
        await transcript.CaptureAsync(new JsonObject { ["type"] = "oversize", ["text"] = new string('x', 2048) }.ToJsonString());
        await transcript.CaptureAsync("""{"type":"turn.completed","password":"another-fixture-secret"}""");
        await transcript.FinishAsync("timed_out", CancellationToken.None);

        var lines = store.Snapshot.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonNode.Parse(line)!).ToArray();
        lines[0]["status"]!.GetValue<string>().ShouldBe("timed_out");
        lines[0]["truncated"]!.GetValue<bool>().ShouldBeTrue();
        lines[0]["omittedToolSummaries"]!.GetValue<long>().ShouldBeGreaterThan(0);
        lines[1]["type"]!.GetValue<string>().ShouldBe("thread.started");
        lines[^1]["type"]!.GetValue<string>().ShouldBe("turn.completed");
        lines[^1]["password"]!.GetValue<string>().ShouldBe("***");
        store.Snapshot.ShouldContain("\"kind\":\"tool_use\"");
        store.Snapshot.ShouldContain("\"kind\":\"command_execution\"");
        store.Snapshot.ShouldNotContain("fixture-secret");
        Encoding.UTF8.GetByteCount(store.Snapshot).ShouldBeLessThanOrEqualTo(store.MaxBytes);
    }

    [Test]
    public async Task Snapshot_within_the_cap_preserves_original_event_order()
    {
        var store = new MemoryStore();
        var transcript = new ReviewCliTranscript(store, default, 1, TimeProvider.System);
        var entry = new JsonObject { ["type"] = "assistant", ["text"] = new string('x', 240) }.ToJsonString();
        const string result = """{"type":"result"}""";
        await transcript.CaptureAsync(entry);
        await transcript.CaptureAsync(result);
        await transcript.FinishAsync("completed", CancellationToken.None);

        store.Snapshot.ShouldContain("\"truncated\":false");
        store.Snapshot.Split('\n').Skip(1).ShouldBe(new[] { entry, result, "" });
    }

    [Test]
    public async Task Native_range_updates_from_partial_to_final_and_preserves_another_resume()
    {
        var runner = new NativeRunner();
        var store = new MemoryStore();
        var capture = new ReviewNativeTranscriptCapture(store, runner, TimeProvider.System);
        var task = Guid.NewGuid();
        var session = Guid.NewGuid();
        var location = new ReviewArtifactLocation(Guid.NewGuid(), Guid.NewGuid(), 1, DateTime.UtcNow);
        var range = new RunnerTaskConversation(task, 1, DateTime.UtcNow, TranscriptFormats.Codex,
            RangeId: Guid.NewGuid(), StartOffset: 0);
        var resume = range with { RangeId = Guid.NewGuid(), LaunchGeneration = range.LaunchGeneration.AddSeconds(1) };
        (await capture.SaveAsync(location, 1, session, range, false, CancellationToken.None)).ShouldBeTrue();
        (await capture.SaveAsync(location, 1, session, range, false, CancellationToken.None)).ShouldBeFalse();
        (await capture.SaveAsync(location, 1, session, range, true, CancellationToken.None)).ShouldBeFalse();
        (await capture.SaveAsync(location, 1, session, resume, false, CancellationToken.None)).ShouldBeTrue();

        var first = await store.ReadAsync(location, 1, ReviewArtifactParts.TranscriptRange(range.RangeId!.Value), CancellationToken.None);
        RetainedTranscriptHeader.Parse(first)!.Status.ShouldBe("final");
        RetainedTranscriptHeader.Parse(store.Snapshot)!.Status.ShouldBe("partial");
        store.Snapshot.ShouldNotContain("fake-private-token");
    }

    [Test]
    public async Task One_shot_collector_reads_only_the_announced_native_file()
    {
        var root = Directory.CreateTempSubdirectory("review-native-");
        try
        {
            var session = Guid.NewGuid();
            var collected = new List<(Guid Id, string Line)>();
            var capture = new ReviewOneShotNativeTranscript(ReviewCliProfiles.ClaudeCodeName,
                new Dictionary<string, string?> { ["CLAUDE_CONFIG_DIR"] = root.FullName },
                (id, line) => { collected.Add((id, line)); return Task.CompletedTask; });
            var project = Directory.CreateDirectory(Path.Combine(root.FullName, "projects", "test-project"));
            await File.WriteAllLinesAsync(Path.Combine(project.FullName, $"{Guid.NewGuid():D}.jsonl"), ["""{"type":"other"}"""]);
            await File.WriteAllTextAsync(Path.Combine(project.FullName, $"{session:D}.jsonl"), """{"type":"assistant"}""" + "\r\n");
            capture.Observe(new JsonObject { ["type"] = "system", ["session_id"] = session.ToString() }.ToJsonString());
            await capture.CollectAsync();
            collected.ShouldBe(new[] { (session, """{"type":"assistant"}""") });
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed class NativeRunner : IRunnerTaskTranscriptReader
    {
        public Task<IReadOnlyList<RunnerTaskConversation>> GetTaskTranscriptRangesAsync(
            Guid sessionId, Guid taskId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RunnerTaskConversation>>([]);

        public Task<RunnerTranscriptRangePage?> ReadTaskTranscriptRangeAsync(Guid sessionId,
            RunnerTranscriptRangeRequest request, CancellationToken ct)
        {
            var data = Encoding.UTF8.GetBytes("""{"type":"assistant","token":"fake-private-token"}""" + "\n");
            return Task.FromResult<RunnerTranscriptRangePage?>(new(data, data.Length, true, request.Seal, data.Length));
        }
    }

    private sealed class MemoryStore : IReviewArtifactStore
    {
        public bool Enabled => true;
        public int MaxBytes => 1024;
        public string Snapshot { get; private set; } = "";
        private readonly Dictionary<(int Attempt, string Part), string> _parts = [];

        public Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
        {
            Snapshot = text;
            _parts[(attempt, part)] = text;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            Task.FromResult(_parts.GetValueOrDefault((attempt, part)));
    }
}
