using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Server.Infrastructure.Data;
using Antiphon.Tests.TestHelpers;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Migrations;

/// <summary>
/// GitHub #182: after AddCardGrillSessions the grill tables exist with their columns and indexes (the session's upstream state
/// as jsonb, the send lines as text, per-person answers, agent pages, card proposals, the inbox); a session with a send, two
/// people's answers, a page, a proposal and an inbox item round-trips through AppDbContext, the state is queryable as jsonb,
/// a duplicate send seq is refused, and deleting the card removes its grill rows.
/// </summary>
[Category("Integration")]
public sealed class CardGrillSchemaTests
{
    [Test]
    public async Task Migrated_grill_tables_round_trip_a_session_with_its_sends_answers_pages_proposals_and_inbox()
    {
        await using var isolated = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(isolated.ConnectionString));
        (await db.Database.GetAppliedMigrationsAsync()).ShouldContain("20261207033927_AddCardGrillSessions");

        async Task<List<string>> Columns(string table) => await db.Database.SqlQueryRaw<string>($"""
            SELECT column_name || ':' || data_type || ':' || is_nullable AS "Value"
            FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = '{table}'
            """).ToListAsync();
        var sessions = await Columns("CardGrillSessions");
        sessions.ShouldContain("StateJson:jsonb:NO");
        sessions.ShouldContain("PeopleJson:jsonb:NO");
        sessions.ShouldContain("Decider:character varying:YES");
        sessions.ShouldContain("Version:integer:NO");
        (await Columns("CardGrillEvents")).ShouldContain("LineJson:text:NO");
        (await Columns("CardGrillEvents")).ShouldContain("DeliveredAt:timestamp with time zone:YES");
        (await Columns("CardGrillAnswers")).ShouldContain("AnswerJson:jsonb:NO");
        (await Columns("CardAgentPages")).ShouldContain("Content:text:NO");
        (await Columns("CardChangeProposals")).ShouldContain("Diff:text:NO");
        (await Columns("InboxItems")).ShouldContain("ReadAt:timestamp with time zone:YES");
        var indexes = await db.Database.SqlQueryRaw<string>("""
            SELECT indexname AS "Value" FROM pg_indexes WHERE schemaname = current_schema()
              AND tablename IN ('CardGrillSessions','CardGrillEvents','CardGrillAnswers','CardAgentPages','CardChangeProposals','InboxItems')
            """).ToListAsync();
        foreach (var index in new[]
                 {
                     "IX_CardGrillSessions_CardId_CreatedAt", "IX_CardGrillEvents_SessionId_Seq", "IX_CardGrillAnswers_SessionId_QuestionId_At",
                     "IX_CardAgentPages_CardId_Name_Version", "IX_CardChangeProposals_CardId_CreatedAt", "IX_InboxItems_Recipient_CreatedAt",
                 })
            indexes.ShouldContain(index);

        var now = new DateTime(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);
        var project = new Project
        {
            Id = Guid.NewGuid(), Name = "grill " + Guid.NewGuid().ToString("N"), GitRepositoryUrl = "https://example.test/grill.git", CreatedAt = now, UpdatedAt = now,
        };
        var board = new Board { Id = Guid.NewGuid(), ProjectId = project.Id, Name = "grill", CreatedAt = now, UpdatedAt = now };
        var column = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = board.Id, StateKey = "backlog", Name = "Backlog", CardStatus = CardStatus.Backlog, CreatedAt = now, UpdatedAt = now,
        };
        var card = new Card
        {
            Id = Guid.NewGuid(), BoardId = board.Id, BoardColumnId = column.Id, Identifier = "CARD-9182", Title = "Drafts", Description = "Body",
            CreatedAt = now, UpdatedAt = now,
        };
        db.AddRange(project, board, column, card);
        var session = new CardGrillSession
        {
            Id = Guid.NewGuid(), CardId = card.Id, Topic = "Draft storage", Version = 1, LastSeq = 1, Owner = "agent-bot", Decider = "carol",
            StateJson = """{"topic":"Draft storage","questions":[{"id":"q1","round":1,"title":"Where?","status":"open","rec":{"option":"A"}}]}""",
            PeopleJson = """["alice","bob"]""", UpstreamCommit = "fc0de407ff3ca5c981304afba0ecf059ed5ce6cd", CreatedBy = "agent-bot", CreatedAt = now, UpdatedAt = now,
        };
        db.Set<CardGrillSession>().Add(session);
        const string line = """{"type":"send","seq":1,"at":"2026-12-07T12:00:00.000Z","actions":[{"q":"q1","type":"answer","kind":"accept","by":"alice"}]}""";
        db.Set<CardGrillEvent>().Add(new CardGrillEvent { Id = Guid.NewGuid(), SessionId = session.Id, Seq = 1, By = "alice", LineJson = line, At = now });
        db.Set<CardGrillAnswer>().AddRange(
            new CardGrillAnswer { Id = Guid.NewGuid(), SessionId = session.Id, QuestionId = "q1", By = "alice", AnswerJson = """{"kind":"accept"}""", At = now },
            new CardGrillAnswer { Id = Guid.NewGuid(), SessionId = session.Id, QuestionId = "q1", By = "bob", AnswerJson = """{"kind":"option","option":"B"}""", Note = "diffs", At = now.AddMinutes(1) });
        db.Set<CardAgentPage>().Add(new CardAgentPage { Id = Guid.NewGuid(), CardId = card.Id, SessionId = session.Id, Name = "visual", Version = 1, Kind = "html", Content = "<p>v1</p>", CreatedBy = "agent-bot", CreatedAt = now });
        db.Set<CardChangeProposal>().Add(new CardChangeProposal
        {
            Id = Guid.NewGuid(), CardId = card.Id, SessionId = session.Id, Checkpoint = "final", BaseDescription = "Body", ProposedDescription = "Body\nMore",
            Diff = " Body\n+More\n", ProposedBy = "agent-bot", CreatedAt = now,
        });
        db.Set<InboxItem>().Add(new InboxItem { Id = Guid.NewGuid(), Recipient = "alice", Kind = "grill-asked", Title = "asked", CardId = card.Id, SourceId = session.Id, CreatedAt = now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await db.Set<CardGrillEvent>().SingleAsync(e => e.SessionId == session.Id)).LineJson.ShouldBe(line, "the send line is kept byte for byte");
        (await db.Set<CardGrillAnswer>().Where(a => a.SessionId == session.Id).OrderBy(a => a.At).Select(a => a.By).ToListAsync()).ShouldBe(["alice", "bob"]);
        (await db.Database.SqlQuery<string>($"""
            SELECT "StateJson" -> 'questions' -> 0 ->> 'title' AS "Value" FROM "CardGrillSessions" WHERE "Id" = {session.Id}
            """).SingleAsync()).ShouldBe("Where?");
        (await db.Set<InboxItem>().Where(i => i.Recipient == "alice" && i.ReadAt == null).CountAsync()).ShouldBe(1);

        db.Set<CardGrillEvent>().Add(new CardGrillEvent { Id = Guid.NewGuid(), SessionId = session.Id, Seq = 1, By = "bob", LineJson = line, At = now });
        await Should.ThrowAsync<DbUpdateException>(() => db.SaveChangesAsync());
        db.ChangeTracker.Clear();

        await db.Cards.Where(c => c.Id == card.Id).ExecuteDeleteAsync();
        (await db.Set<CardGrillSession>().CountAsync(s => s.CardId == card.Id)).ShouldBe(0);
        (await db.Set<CardGrillAnswer>().CountAsync(a => a.SessionId == session.Id)).ShouldBe(0);
        (await db.Set<CardAgentPage>().CountAsync(p => p.CardId == card.Id)).ShouldBe(0);
        (await db.Set<CardChangeProposal>().CountAsync(p => p.CardId == card.Id)).ShouldBe(0);
    }
}
