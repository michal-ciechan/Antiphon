using Antiphon.SessionRunner.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Unit")]
public sealed class RunnerTaskConversationTests
{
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
                new HerdrPaneSidecar
                {
                    SessionId = sessionId,
                    WorkspaceKey = "test",
                    WorkspaceId = "workspace",
                    TabId = "tab",
                    PaneId = "pane",
                    AcceptedStartedAt = resumedAt,
                }, settings, events, NullLogger.Instance, "test exit");
            recovered.ToDto().TaskConversations!.ShouldBe(new[]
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
