using System.IO.Compression;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="DiagnosticsBundleService"/>'s database sections over an in-memory <see cref="IDiagnosticsBundleStore"/>
/// (CARD-1729 Phase 9): the project directories (plus the agent's working directory) feed the redactor; the session
/// section reads the session, the working state with the <c>file.member</c> tag the static read took from <c>BuildAsync</c>, the queue and the
/// incidents of the session or the agent, and writes them under the names the anonymous projections had; the
/// transcript-kinds section writes the newest page oldest first. A missing session is an errors.txt line. The runner,
/// agent and attention sections fail into errors.txt here (none is supplied). DiagnosticsBundleServiceTests keeps the
/// end-to-end cases on PostgreSQL; Phase9DiagnosticsBundleStoreTests covers the queries.
/// </summary>
[Category("Unit")]
public sealed class DiagnosticsBundleServiceUnitTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Console_keeps_task_branches_and_masks_keys_after_letters_underscores_and_escaped_newlines()
    {
        const string branch = "feat/card-task-deadbeef";
        const string key = "sk-ant-api03-test-fixture";
        var entry = new ConsoleEntry(At, "error", $"{branch} data{key} _{key}\n{key}");

        using var stream = await Service(new FakeStore()).BuildAsync(new BugReportRequest(Console: [entry]), null, default);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        using var console = JsonDocument.Parse(Read(zip, "console.json"));

        console.RootElement[0].GetProperty("message").GetString().ShouldBe($"{branch} datask-*** _sk-***\nsk-***");
    }

    [Test]
    public async Task Session_and_transcript_sections_write_the_store_rows_under_the_projection_names()
    {
        var agent = Guid.NewGuid();
        var session = new AgentSession
        {
            Id = Guid.NewGuid(), DefinitionName = "claude", AgentKind = AgentKind.ClaudeCode, Status = SessionStatus.Running,
            Cwd = "/w", CreatedAt = At,
        };
        var incident = new DiagnosticsIncidentRow(Guid.NewGuid(), agent, session.Id, "SessionStuck", "Critical", "stuck",
            null, 9, "why", At);
        var store = new FakeStore
        {
            Session = session,
            Working = true,
            Queue = [new SessionQueuedMessage { Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 1, Body = "hello" }],
            Incidents = [incident],
            Kinds = [new DiagnosticsTranscriptKindRow(9, At, "AssistantText", "assistant", 4), new DiagnosticsTranscriptKindRow(8, null, "UserPrompt", null, 0)],
        };

        using var stream = await Service(store).BuildAsync(new BugReportRequest(AgentId: agent, SessionId: session.Id), null, default);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        store.Calls.ShouldBe(["projects", "agent-cwd:" + agent, "session:" + session.Id,
            "working:" + session.Id + ":" + SessionMessageQueueService.FallbackCaller("DiagnosticsBundleService.cs", "BuildAsync"), "queue:" + session.Id,
            "incidents:" + session.Id + ":" + agent, "kinds:" + session.Id]);
        using var json = JsonDocument.Parse(Read(zip, "session.json"));
        json.RootElement.GetProperty("working").GetBoolean().ShouldBeTrue();
        json.RootElement.GetProperty("queue").GetArrayLength().ShouldBe(1);
        var written = json.RootElement.GetProperty("incidents")[0];
        written.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["id", "agentId", "sessionId", "kind", "severity", "message", "exitSignal", "failureReason", "createdAt"]);
        written.GetProperty("kind").GetString().ShouldBe("SessionStuck");
        Values(Read(zip, "transcript-kinds.jsonl")).Select(value =>
                string.Join(" ", value.EnumerateObject().Select(p => p.Name + "=" + p.Value)))
            .ShouldBe(["seq=8 kind=UserPrompt len=0", "seq=9 ts=" + JsonSerializer.Serialize(At).Trim('"') + " kind=AssistantText role=assistant len=4"]);
    }

    [Test]
    public async Task A_missing_session_is_an_error_line_and_no_agent_reads_no_working_directory()
    {
        var store = new FakeStore();
        var sessionId = Guid.NewGuid();

        using var stream = await Service(store).BuildAsync(new BugReportRequest(SessionId: sessionId), null, default);
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

        store.Calls.ShouldBe(["projects", "session:" + sessionId, "kinds:" + sessionId]);
        Read(zip, "errors.txt").ShouldContain($"session: Session {sessionId} was not found.");
    }

    /// <summary>The file's JSON values (each entry is written indented, so one value spans several lines).</summary>
    private static List<JsonElement> Values(string text)
    {
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(text), new JsonReaderOptions { AllowMultipleValues = true });
        var values = new List<JsonElement>();
        while (reader.Read())
        {
            using var document = JsonDocument.ParseValue(ref reader);
            values.Add(document.RootElement.Clone());
        }
        return values;
    }

    private static string Read(ZipArchive zip, string name)
    {
        using var reader = new StreamReader(zip.GetEntry(name).ShouldNotBeNull().Open());
        return reader.ReadToEnd();
    }

    private static DiagnosticsBundleService Service(FakeStore store) =>
        new(store, null!, null!, null!, TimeProvider.System, NullLogger<DiagnosticsBundleService>.Instance);

    private sealed class FakeStore : IDiagnosticsBundleStore
    {
        public AgentSession? Session { get; init; }
        public bool Working { get; init; }
        public List<SessionQueuedMessage> Queue { get; init; } = [];
        public List<DiagnosticsIncidentRow> Incidents { get; init; } = [];
        public List<DiagnosticsTranscriptKindRow> Kinds { get; init; } = [];
        public List<string> Calls { get; } = [];

        public Task<List<string>> ListProjectDirectoriesAsync(CancellationToken ct) => Record("projects", new List<string>());

        public Task<string?> FindAgentWorkingDirectoryAsync(Guid agentId, CancellationToken ct) =>
            Record<string?>("agent-cwd:" + agentId, "/w");

        public Task<AgentSession?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
            Record("session:" + sessionId, Session);

        public Task<bool> IsWorkingAsync(Guid sessionId, string caller, CancellationToken ct) =>
            Record("working:" + sessionId + ":" + caller, Working);

        public Task<List<SessionQueuedMessage>> ListQueuedMessagesAsync(Guid sessionId, CancellationToken ct) =>
            Record("queue:" + sessionId, Queue.ToList());

        public Task<List<DiagnosticsIncidentRow>> ListIncidentsAsync(Guid sessionId, Guid? agentId, CancellationToken ct) =>
            Record("incidents:" + sessionId + ":" + agentId, Incidents.ToList());

        public Task<List<DiagnosticsTranscriptKindRow>> ListTranscriptKindsAsync(Guid sessionId, CancellationToken ct) =>
            Record("kinds:" + sessionId, Kinds.ToList());

        private Task<T> Record<T>(string call, T result)
        {
            Calls.Add(call);
            return Task.FromResult(result);
        }
    }
}
