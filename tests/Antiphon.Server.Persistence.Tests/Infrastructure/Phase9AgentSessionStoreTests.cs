using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.SessionRunner.Contracts;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9, round (d): the session store's row lock and the Starting-to-Running stamp.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentSessionStoreTests
{
    [Test]
    public async Task Session_row_lock_waits_for_the_holder()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            await seed.SaveChangesAsync();
        }

        await using var held = new AppDbContext(options);
        await using var waiting = new AppDbContext(options);
        var heldStore = new AgentSessionStore(held);
        await using var first = await heldStore.BeginAsync(CancellationToken.None);
        await heldStore.LockSessionForUpdateAsync(session.Id, CancellationToken.None);
        var rowWait = new AgentSessionStore(waiting).LockSessionForUpdateAsync(session.Id, CancellationToken.None);
        await Task.Delay(300);
        rowWait.IsCompleted.ShouldBeFalse("SELECT * FOR UPDATE waits for the first transaction");

        await first.CommitAsync(CancellationToken.None);
        await rowWait;
    }

    [Test]
    public async Task MarkStartingSessionRunning_updates_only_a_starting_row_of_that_generation()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Starting, At);
        await using (var seed = new AppDbContext(options))
        {
            seed.AgentSessions.Add(session);
            await seed.SaveChangesAsync();
        }

        var runningAt = At.AddMinutes(1);
        await using (var db = new AppDbContext(options))
        {
            var store = new AgentSessionStore(db);
            (await store.MarkStartingSessionRunningAsync(session.Id, At, runningAt, CancellationToken.None)).ShouldBe(1);
            (await store.MarkStartingSessionRunningAsync(session.Id, At, runningAt.AddMinutes(1), CancellationToken.None)).ShouldBe(0);
        }

        await using var verify = new AppDbContext(options);
        var row = await verify.AgentSessions.AsNoTracking().SingleAsync(s => s.Id == session.Id);
        row.Status.ShouldBe(SessionStatus.Running);
        row.LastSeenAt.ShouldBe(runningAt);
    }

    /// <summary>
    /// CARD-2940. mutation: no extra line. red: hasEarlier of the first page. mutation: no cut at the prompt. red: its first line.
    /// mutation: before includes the line itself. red: the second page.
    /// </summary>
    [Test]
    public async Task A_transcript_is_read_from_its_end_in_pages_that_start_at_a_prompt()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        var options = TestDbFixture.CreateDbContextOptions(schema.ConnectionString);
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, At);
        await using var db = new AppDbContext(options);
        db.AgentSessions.AddRange(session, other);
        // Prompts at 10, 40 and 80; the numbers have gaps, as real ones do.
        foreach (var sequence in Enumerable.Range(1, 10).Select(n => n * 10L))
        {
            var kind = sequence is 10 or 40 or 80 ? TranscriptKinds.UserPrompt : TranscriptKinds.AssistantText;
            db.TranscriptEntries.Add(Line(session.Id, sequence, kind));
            db.TranscriptEntries.Add(Line(other.Id, sequence, TranscriptKinds.UserPrompt));
        }
        await db.SaveChangesAsync();
        var store = new AgentSessionStore(db);
        async Task<string> Page(long? before, int last)
        {
            var (entries, hasEarlier) = await store.TranscriptPageAsync(session.Id, before, last, CancellationToken.None);
            return string.Join(',', entries.Select(entry => entry.Sequence)) + (hasEarlier ? " and earlier" : "");
        }

        (await Page(null, 5)).ShouldBe("80,90,100 and earlier");
        (await Page(80, 5)).ShouldBe("40,50,60,70 and earlier");
        (await Page(40, 5)).ShouldBe("10,20,30");
        (await Page(null, 2)).ShouldBe("90,100 and earlier", "a page without a prompt is given as it is");
        (await Page(null, 10)).ShouldBe("10,20,30,40,50,60,70,80,90,100");
        (await Page(10, 5)).ShouldBe("");
    }

    private static TranscriptEntry Line(Guid sessionId, long sequence, string kind) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = kind, Text = "x",
    };

    private static readonly DateTime At = new(2026, 12, 6, 8, 0, 0, DateTimeKind.Utc);
}
