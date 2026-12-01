using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>
/// CARD-1729 Phase 9: the EF <see cref="TranscriptUsageReader"/> against Postgres, on the rules its in-memory fake
/// mirrors: each API call once, unattributed entries each, an untimed entry always, a timed one only in (after, until].
/// </summary>
[Category("Integration")]
public sealed class TranscriptUsageReaderTests
{
    [Test]
    public async Task Counts_each_call_once_inside_the_window()
    {
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions());
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, at);
        db.AgentSessions.Add(session);
        var seq = 0L;
        TranscriptEntry Entry(DateTime? when, string? call, int input, int read, int write, int output) => new()
        {
            Id = Guid.NewGuid(),
            AgentSessionId = session.Id,
            Sequence = ++seq,
            Kind = "AssistantText",
            Text = "work",
            Timestamp = when,
            ApiCallId = call,
            InputTokens = input,
            CacheReadTokens = read,
            CacheCreationTokens = write,
            OutputTokens = output,
            CreatedAt = at,
        };
        // One call, three lines repeating its usage: counted once.
        db.TranscriptEntries.AddRange(Entry(at.AddMinutes(1), "msg_a", 400, 2_000, 30, 5),
            Entry(at.AddMinutes(1), "msg_a", 400, 2_000, 30, 5), Entry(at.AddMinutes(1), "msg_a", 400, 2_000, 30, 5));
        // Unattributed entries count each; an untimed one counts whatever the window.
        db.TranscriptEntries.AddRange(Entry(at.AddMinutes(2), null, 10, 0, 0, 1), Entry(null, null, 20, 0, 0, 2));
        // At the exclusive lower bound, and after the inclusive upper bound: not counted.
        db.TranscriptEntries.AddRange(Entry(at, "msg_before", 9_000, 0, 0, 0),
            Entry(at.AddMinutes(10).AddSeconds(1), "msg_after", 9_000, 0, 0, 0));
        // At the inclusive upper bound: counted.
        db.TranscriptEntries.Add(Entry(at.AddMinutes(10), "msg_edge", 1, 1, 1, 1));
        await db.SaveChangesAsync();

        var usage = await new TranscriptUsageReader(db).ForSessionAsync(session.Id, at, at.AddMinutes(10), CancellationToken.None);

        usage.InputTokens.ShouldBe(400 + 10 + 20 + 1);
        usage.CacheReadTokens.ShouldBe(2_000 + 1);
        usage.CacheCreationTokens.ShouldBe(30 + 1);
        usage.OutputTokens.ShouldBe(5 + 1 + 2 + 1);
        (await new TranscriptUsageReader(db).ForSessionAsync(session.Id, null, at, CancellationToken.None))
            .InputTokens.ShouldBe(9_000 + 20, "with no lower bound the boundary call counts; the untimed entry always counts");
    }
}
