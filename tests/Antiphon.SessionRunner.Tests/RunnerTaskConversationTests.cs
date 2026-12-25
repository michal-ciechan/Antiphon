using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Unit")]
public sealed class RunnerTaskConversationTests
{
    [Test]
    public void Warm_handoff_seals_the_previous_task_and_rejects_cross_task_reads()
    {
        var root = Directory.CreateTempSubdirectory("task-transcript-range-");
        try
        {
            var path = Path.Combine(root.FullName, $"{Guid.NewGuid():D}.jsonl");
            File.WriteAllText(path, """{"type":"first"}""" + "\n");
            var session = Guid.NewGuid();
            var first = new RunnerTaskLaunch(Guid.NewGuid(), 1);
            var second = new RunnerTaskLaunch(Guid.NewGuid(), 2);
            var generation = DateTime.UtcNow;
            var launch = new RunnerLaunchRequest(session, "fake", [], new Dictionary<string, string>(), root.FullName,
                80, 24, TaskLaunch: first);
            var sidecar = (new TranscriptSidecar { SessionId = session, TranscriptPath = path })
                .WithTaskLaunch(launch, generation)
                .Handoff(second, generation);
            File.AppendAllText(path, """{"type":"second"}""" + "\n");
            var disk = TranscriptSidecar.PathFor(root.FullName, session);
            sidecar.SaveAtomic(disk);
            sidecar = TranscriptSidecar.TryLoad(disk)!;
            var old = sidecar.TaskConversations![0];
            var current = sidecar.TaskConversations[1];
            NativeTranscriptRanges.Read(sidecar, new(second.TaskId, second.Attempt, old.RangeId!.Value, 0)).ShouldBeNull();

            var oldPage = NativeTranscriptRanges.Read(sidecar, new(first.TaskId, first.Attempt, old.RangeId.Value, 0))!;
            var newPage = NativeTranscriptRanges.Read(sidecar, new(second.TaskId, second.Attempt, current.RangeId!.Value, 0))!;
            System.Text.Encoding.UTF8.GetString(oldPage.Data).ShouldBe("""{"type":"first"}""" + "\n");
            System.Text.Encoding.UTF8.GetString(newPage.Data).ShouldBe("""{"type":"second"}""" + "\n");
            oldPage.Final.ShouldBeTrue();
            newPage.Final.ShouldBeFalse();
            sidecar.Handoff(second, generation).ShouldBeSameAs(sidecar);
        }
        finally { root.Delete(recursive: true); }
    }

    [Test]
    [Arguments(TranscriptFormats.Claude)]
    [Arguments(TranscriptFormats.Codex)]
    [Arguments(TranscriptFormats.Grok)]
    public async Task Binding_survives_exit_recovery_and_preserves_resumed_attempt(string format)
    {
        var root = Directory.CreateTempSubdirectory("task-conversation-");
        try
        {
            var settings = new SessionRunnerSettings { SessionLogPath = root.FullName };
            var events = new SessionRunnerEventHub();
            var sessionId = Guid.NewGuid();
            var taskId = Guid.NewGuid();
            var nativeId = Guid.NewGuid().ToString("D");
            var startedAt = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
            var path = format == TranscriptFormats.Grok
                ? Path.Combine(root.FullName, nativeId, "updates.jsonl")
                : Path.Combine(root.FullName, nativeId + ".jsonl");
            if (format == TranscriptFormats.Codex)
                File.WriteAllText(path, $$"""{"type":"session_meta","payload":{"id":"{{nativeId}}" } }""" + "\n");

            var request = new RunnerLaunchRequest(sessionId, "fake", [], new Dictionary<string, string>(),
                root.FullName, 80, 24, TranscriptEnabled: true, TranscriptFormat: format,
                TaskLaunch: new RunnerTaskLaunch(taskId, 1));
            var sidecar = new TranscriptSidecar { SessionId = sessionId, Format = format };
            await using (var session = Open(startedAt))
            {
                session.SaveLaunchSidecar(sidecar, request);
                session.ToDto().TaskConversations!.Single().TranscriptPath.ShouldBeNull();
                session.RecordTranscriptBinding(path, TranscriptBindMethods.Discovery);
                session.RecordTranscriptBinding(path, TranscriptBindMethods.Sidecar);
                session.ToDto().TaskConversations!.Single().NativeConversationId.ShouldBe(nativeId);
            }

            var resumedAt = startedAt.AddMinutes(1);
            await using (var resumed = Open(resumedAt))
            {
                resumed.SaveLaunchSidecar(sidecar with { ResumeLaunch = true },
                    request with { TaskLaunch = new RunnerTaskLaunch(taskId, 2) });
                resumed.RecordTranscriptBinding(path, TranscriptBindMethods.Discovery);
            }

            await using var recovered = SessionRunnerRuntime.RunnerSession.CreateAdoptedHerdrExited(
                HerdrSessionState.Retired(new HerdrPaneSidecar
                {
                    SessionId = sessionId,
                    WorkspaceKey = "test",
                    WorkspaceId = "workspace",
                    TabId = "tab",
                    PaneId = "pane",
                    AcceptedStartedAt = resumedAt,
                }), settings, events, NullLogger.Instance, "test exit");
            var conversations = recovered.ToDto().TaskConversations!;
            conversations.Select(row => row.RangeId).Distinct().Count().ShouldBe(2);
            conversations.Select(row => row with { RangeId = null, StartOffset = null, EndOffset = null, ShutdownOffset = null }).ShouldBe(new[]
            {
                new RunnerTaskConversation(taskId, 1, startedAt, format, nativeId, path),
                new RunnerTaskConversation(taskId, 2, resumedAt, format, nativeId, path),
            });

            SessionRunnerRuntime.RunnerSession Open(DateTime generation)
            {
                var session = new SessionRunnerRuntime.RunnerSession(sessionId, settings, events, NullLogger.Instance);
                session.BindAcceptedGeneration(generation);
                return session;
            }
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
