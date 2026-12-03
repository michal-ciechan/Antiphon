using System.Text;
using System.Text.Json.Nodes;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Review;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Review;

[Category("Unit")]
public sealed class ReviewCliTranscriptTests
{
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

    private sealed class MemoryStore : IReviewArtifactStore
    {
        public bool Enabled => true;
        public int MaxBytes => 1024;
        public string Snapshot { get; private set; } = "";

        public Task WriteAsync(ReviewArtifactLocation location, int attempt, string part, string text, CancellationToken ct)
        {
            Snapshot = text;
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<ReviewArtifactPart>> ListAsync(ReviewArtifactLocation location, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task DeleteAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<int> DeleteOlderThanAsync(DateTimeOffset cutoff, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<string?> ReadAsync(ReviewArtifactLocation location, int attempt, string part, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
