using System.Diagnostics;
using System.Text.Json;
using Antiphon.FakeLlmApi;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.Agents;

namespace Antiphon.SessionRunner.Tests;

/// <summary>One owned Codex turn. A pane transition is timing evidence only.</summary>
internal static class HerdrCodexTurn
{
    internal sealed record Status(string Pane, string? Value, TimeSpan At);
    internal sealed record Entry(RunnerTranscriptEvent Event, TimeSpan At);
    internal sealed record Verdict(TimeSpan? Prompt, TimeSpan? Reply, TimeSpan? End, TimeSpan? Done, bool Receipt);

    internal static HerdrClient SelectClient(string? pin, HerdrClient? owned, HerdrClient ambient) =>
        pin switch
        {
            null => ambient,
            "0.9.5" when owned != null => owned,
            _ => throw new InvalidOperationException("The pinned Codex timing row requires its own Herdr 0.9.5 server."),
        };

    internal static Verdict Evaluate(Guid session, string pane, long floor, string prompt, string reply,
        bool authenticatedPost, IEnumerable<Entry> transcript, IEnumerable<Status> statuses, TimeSpan window)
    {
        TimeSpan? received = null, answered = null, ended = null, done = null;
        foreach (var (item, at) in transcript)
        {
            if (item.SessionId != session || item.Sequence <= floor || at < TimeSpan.Zero || at > window) continue;
            if (item.Kind == TranscriptKinds.UserPrompt)
            {
                if (received != null) break;
                if (PromptSubmissionMatch.IsCompleteIn(prompt, item.Text)) received = at;
            }
            if (received == null) continue;
            if (item.Kind == TranscriptKinds.AssistantText)
            {
                if (item.Text != reply) break;
                answered = at;
            }
            if (item.Kind == TranscriptKinds.TurnEnd)
            {
                if (answered != null && TranscriptKinds.IsReportBoundary(item.Kind, item.StopReason)) ended = at;
                break;
            }
        }

        string? previous = null;
        foreach (var status in statuses)
        {
            if (status.Pane != pane) continue;
            if (status.Value == "done" && previous is not (null or "done")
                && status.At > TimeSpan.Zero && status.At <= window)
            {
                done = status.At;
                break;
            }
            previous = status.Value;
        }
        return new(received, answered, ended, done, authenticatedPost && ended != null);
    }

    internal static async Task MeasureAsync(SessionRunnerRuntime runtime, Guid session, string pane,
        HerdrClient client, FakeLlmApiServer stub, string prompt, string nonce, string reply, string syntheticKey,
        string version, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var events = runtime.Subscribe(stop.Token);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var statusTrace = new List<Status>();
        var transcript = new List<Entry>();
        var changed = new SemaphoreSlim(0);
        var started = Stopwatch.GetTimestamp();
        var submitted = false;
        var sync = new object();
        var statusReader = ReadStatusAsync(stop.Token);
        var transcriptReader = ReadTranscriptAsync(stop.Token);
        try
        {
            await await Task.WhenAny(ready.Task, statusReader).WaitAsync(TimeSpan.FromSeconds(5), ct);
            long floor;
            lock (sync)
            {
                floor = runtime.GetTranscript(session).LastSequence;
                started = Stopwatch.GetTimestamp();
                submitted = true;
            }
            await HerdrRealCliCanarySupport.SendWrappedBodyAsync(runtime, session, prompt, ct);
            var hit = await stub.Requests.WaitForAsync(r => r.Method == "POST" && r.Path == "/v1/responses"
                && r.Body.Contains(nonce, StringComparison.Ordinal), TimeSpan.FromSeconds(60), ct);
            var post = Stopwatch.GetElapsedTime(started);
            var authenticated = hit != null && hit.Headers.TryGetValue("Authorization", out var header)
                && header.SequenceEqual(new[] { $"Bearer {syntheticKey}" });
            var window = post + TimeSpan.FromSeconds(45);
            Verdict result;
            while (true)
            {
                lock (sync)
                    result = Evaluate(session, pane, floor, prompt, reply, authenticated, transcript, statusTrace, window);
                if (!authenticated || (result.Receipt && result.Done != null)) break;
                var left = window - Stopwatch.GetElapsedTime(started);
                if (left <= TimeSpan.Zero) break;
                var next = changed.WaitAsync(left, stop.Token);
                var completed = await Task.WhenAny(next, statusReader, transcriptReader);
                await completed;
                if (completed != next) throw new InvalidOperationException("Herdr turn observation stopped early.");
            }

            static string Ms(TimeSpan? span) => span?.TotalMilliseconds.ToString("F1") ?? "missing-or-late";
            Console.WriteLine($"Herdr {version} postMs={Ms(hit == null ? null : post)} authenticated={authenticated} "
                + $"promptMs={Ms(result.Prompt)} replyMs={Ms(result.Reply)} endMs={Ms(result.End)} "
                + $"doneMs={Ms(result.Done)} windowMs={Ms(window)} receipt={result.Receipt}");
            if (!result.Receipt) throw new InvalidOperationException("No authenticated, transcript-confirmed Codex turn.");
            if (result.Done == null) throw new InvalidOperationException("Missing or late Herdr done transition.");
        }
        finally
        {
            await stop.CancelAsync();
            try { await Task.WhenAll(statusReader, transcriptReader); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally { changed.Dispose(); }
        }

        async Task ReadStatusAsync(CancellationToken token)
        {
            await foreach (var evt in client.SubscribeEventsAsync(
                [new HerdrSubscription(HerdrEventTypes.PaneAgentStatusChangedSubscribe, pane)], token,
                async inner =>
                {
                    var baseline = await client.PaneGetAsync(pane, inner);
                    if (baseline.PaneId != pane) throw new InvalidDataException("Wrong baseline pane.");
                    lock (sync) statusTrace.Add(new(pane, baseline.AgentStatus, TimeSpan.Zero));
                    ready.SetResult();
                }))
            {
                if (evt.Name is not (HerdrEventTypes.PaneAgentStatusChangedWire or HerdrEventTypes.PaneAgentStatusChangedWireDotted))
                    continue;
                var status = evt.Data.Deserialize<HerdrPaneStatusEventData>()!;
                lock (sync) statusTrace.Add(new(status.PaneId, status.AgentStatus,
                    submitted ? Stopwatch.GetElapsedTime(started) : TimeSpan.Zero));
                changed.Release();
            }
        }

        async Task ReadTranscriptAsync(CancellationToken token)
        {
            await foreach (var item in events.ReadAllAsync(token))
            {
                if (item.EventName != SessionRunnerEventNames.SessionTranscript) continue;
                var row = JsonSerializer.Deserialize<RunnerTranscriptEvent>(item.Json)!;
                lock (sync) transcript.Add(new(row, Stopwatch.GetElapsedTime(started)));
                changed.Release();
            }
        }
    }
}
