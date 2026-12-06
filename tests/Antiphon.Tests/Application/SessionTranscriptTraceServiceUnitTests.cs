using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// The session trace export over an in-memory <see cref="ISessionTranscriptTraceStore"/> (CARD-1729 Phase 9). The route,
/// its callers and the mapped spans stay on PostgreSQL in <c>ReviewTranscriptTraceApiTests</c>.
/// </summary>
[Category("Unit")]
public sealed class SessionTranscriptTraceServiceUnitTests
{
    private static readonly DateTime Start = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task An_unknown_session_is_not_found_before_any_row_read()
    {
        var store = new Store(null);

        await Should.ThrowAsync<NotFoundException>(() =>
            new SessionTranscriptTraceService(store, new FakeTimeProvider()).ExportAsync(Guid.NewGuid(), null, false, default));
        store.RowReads.ShouldBeEmpty();
    }

    [Test]
    [Arguments(null, false, "application/json", ".otlp.json")]
    [Arguments("jsonl", true, "application/x-ndjson", ".jsonl")]
    public async Task The_rows_are_read_once_one_past_the_cap_with_text_only_on_request(
        string? format, bool content, string contentType, string suffix)
    {
        var header = new SessionTraceHeader(Guid.NewGuid(), "", AgentKind.ClaudeCode, SessionStatus.Stopped, Start, Start,
            Start.AddMinutes(5), "claude-opus-4");
        var store = new Store(header);

        var document = await new SessionTranscriptTraceService(store, new FakeTimeProvider())
            .ExportAsync(header.Id, format, content, default);

        store.RowReads.ShouldBe([(header.Id, SessionTranscriptTraceService.MaxRows + 1, content)]);
        document.ContentType.ShouldBe(contentType);
        document.FileName.ShouldBe($"session-{header.Id:N}{suffix}");
        document.Content.ShouldContain(header.Id.ToString("N"));
    }

    private sealed class Store(SessionTraceHeader? header) : ISessionTranscriptTraceStore
    {
        public List<(Guid SessionId, int Take, bool IncludeText)> RowReads { get; } = [];

        public Task<SessionTraceHeader?> FindSessionAsync(Guid sessionId, CancellationToken ct) =>
            Task.FromResult(header?.Id == sessionId ? header : null);

        public Task<List<ReviewerTranscriptRow>> ListRowsAsync(Guid sessionId, int take, bool includeText, CancellationToken ct)
        {
            RowReads.Add((sessionId, take, includeText));
            return Task.FromResult(new List<ReviewerTranscriptRow>
            {
                new(1, "UserPrompt", Start.AddMinutes(1), "u1", null, null, null, null, null, null, null, 5, null,
                    null, null, null, null, null, null, null, includeText ? "hello" : null),
            });
        }
    }
}
