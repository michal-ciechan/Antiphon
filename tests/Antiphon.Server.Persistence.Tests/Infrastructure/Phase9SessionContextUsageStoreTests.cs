using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9SessionContextUsageStoreTests
{
    private static readonly DateTime At = DateTime.UnixEpoch.AddDays(1);

    [Test]
    public async Task Fullness_and_diagnostic_reads_keep_usage_boundary_and_command_rows_and_check_the_generation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        session.EffectiveModelId = "claude-opus-4-1";
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var usage = Entry(session.Id, 1, TranscriptKinds.AssistantText, input: 1_000);
        var stub = Entry(session.Id, 2, TranscriptKinds.AssistantText, input: 0);
        stub.IsApiError = true;
        var boundary = Entry(session.Id, 3, TranscriptKinds.CompactBoundary, text: "Conversation compacted (auto)");
        var clear = Entry(session.Id, 4, TranscriptKinds.UserPrompt, text: " <command-name>/clear</command-name>");
        var otherCommand = Entry(session.Id, 5, TranscriptKinds.UserPrompt, text: "<command-name>/model</command-name>");
        var plain = Entry(session.Id, 6, TranscriptKinds.UserPrompt, text: "hello");
        var elsewhere = Entry(other.Id, 1, TranscriptKinds.AssistantText, input: 5);
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.AddRange(session, other);
            seed.TranscriptEntries.AddRange(usage, stub, boundary, clear, otherCommand, plain, elsewhere);
            await seed.SaveChangesAsync();
        }

        await using var db = new AppDbContext(options);
        var store = new SessionContextUsageStore(db);
        var fullness = await store.LoadFullnessRowsAsync([session.Id, other.Id], default);
        fullness.Where(r => r.SessionId == session.Id).Select(r => r.Row.Sequence).Order().ToList().ShouldBe([1L, 2, 3, 4, 5],
            "usage rows, boundaries and local-command prompts; a plain prompt is not read");
        fullness.Single(r => r.SessionId == other.Id).Row.InputTokens.ShouldBe(5);

        var bound = new ContextDiagnosticSession(session.Id, AgentKind.ClaudeCode, "claude-opus-4-1", SessionStatus.Running,
            session.StartedAt, session.LaunchResumedAt, session.EndedAt);
        var rows = (await store.LoadDiagnosticRowsAsync(bound, usesTurnSums: false, default)).ShouldNotBeNull();
        rows.Select(r => r.Sequence).ShouldBe([4L, 3, 1], "newest first; the API-error stub and non-clear commands are left out");
        rows.Single(r => r.Sequence == 4).Text.ShouldBe(" <command-name>/clear</command-name>");
        rows.Single(r => r.Sequence == 1).Text.ShouldBeNull("only boundary and prompt text is read");
        (await store.LoadDiagnosticRowsAsync(bound with { Status = SessionStatus.Stopped }, false, default))
            .ShouldBeNull("a changed generation yields no row");
        (await store.LoadDiagnosticRowsAsync(bound with { Id = other.Id, EffectiveModelId = null }, false, default))
            .ShouldNotBeNull().ShouldHaveSingleItem().Sequence.ShouldBe(1);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static TranscriptEntry Entry(Guid sessionId, long sequence, string kind, int? input = null, string? text = null) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind, Text = text, InputTokens = input,
        OutputTokens = input is null ? null : 1, Model = "claude-opus-4-1", Timestamp = At.AddMinutes(sequence), CreatedAt = At,
    };
}
