using Antiphon.SessionRunner.Contracts;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

[Category("Integration")]
public sealed class Phase9DelegateBindRefusalRecoveryStoreTests
{
    private static readonly DateTime At = new(2026, 12, 6, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Held_report_texts_filter_by_kind_error_dispatch_and_token_newest_first_capped()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        db.AgentSessions.AddRange(session, other);
        long sequence = 0;
        void Entry(AgentSession owner, string? text, string kind = TranscriptKinds.AssistantText, bool? apiError = null,
            DateTime? timestamp = null) => db.TranscriptEntries.Add(new TranscriptEntry
        {
            Id = Guid.NewGuid(), AgentSessionId = owner.Id, Sequence = ++sequence, Kind = kind, Text = text,
            IsApiError = apiError, Timestamp = timestamp, CreatedAt = At,
        });
        Entry(session, "old [tok", timestamp: At.AddMinutes(-1));
        Entry(session, "at dispatch [tok", timestamp: At);
        Entry(session, "no stamp [tok");
        Entry(session, "after [tok", timestamp: At.AddMinutes(1), apiError: false);
        Entry(session, "error [tok", apiError: true);
        Entry(session, "prompt [tok", kind: TranscriptKinds.UserPrompt);
        Entry(session, "no token");
        Entry(session, null);
        Entry(other, "other session [tok");
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new DelegateBindRefusalRecoveryStore(db);

        (await store.ListAssistantTextsContainingAsync(session.Id, At, "[tok", default))
            .ShouldBe(["after [tok", "no stamp [tok"]);
        (await store.ListAssistantTextsContainingAsync(session.Id, null, "[tok", default))
            .ShouldBe(["after [tok", "no stamp [tok", "at dispatch [tok", "old [tok"]);

        for (var i = 0; i < 25; i++)
            Entry(other, $"many [tok {i}");
        await db.SaveChangesAsync();
        var capped = await store.ListAssistantTextsContainingAsync(other.Id, null, "[tok", default);
        capped.Count.ShouldBe(20);
        capped[0].ShouldBe("many [tok 24");
        db.ChangeTracker.Clear();
    }
}
