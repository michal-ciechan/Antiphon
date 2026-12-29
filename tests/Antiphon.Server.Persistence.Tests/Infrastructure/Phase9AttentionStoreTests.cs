using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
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
/// CARD-1729 Phase 9: the <see cref="AttentionStore"/> reads with a projection, a grouping, a join, a correlated
/// subquery or a LIKE floor, against real rows. The remaining reads are single-table filters moved unchanged.
/// </summary>
[Category("Integration")]
public sealed class Phase9AttentionStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Session_task_and_pending_intent_reads_project_group_and_join_untracked()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var held = Phase9Rows.Session(AgentKind.Codex, SessionStatus.Running, Now.AddHours(-2));
        var idle = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now.AddHours(-2));
        var stopped = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Stopped, Now.AddHours(-2));
        db.AgentSessions.AddRange(held, idle, stopped);
        var failed = Phase9Rows.Task(Now.AddHours(-1), sessionId: held.Id, status: AgentTaskStatus.Failed);
        var working = Phase9Rows.Task(Now.AddHours(-1), sessionId: held.Id, status: AgentTaskStatus.Working);
        var failedOnStopped = Phase9Rows.Task(Now.AddHours(-1), sessionId: stopped.Id, status: AgentTaskStatus.Failed);
        db.AgentTasks.AddRange(failed, working, failedOnStopped);
        AgentIncident Intent(Guid sessionId, string reason, DateTime at) => new()
        {
            Id = Guid.NewGuid(), SessionId = sessionId, Kind = AgentIncidentKind.RunnerSlotReleaseIntent,
            Severity = AlertSeverity.Warning, Message = "m", FailureReason = reason, CreatedAt = at,
        };
        var oldest = Intent(idle.Id, RunnerSlotIntentMarkers.Pending + "release:a", Now.AddMinutes(-30));
        db.AgentIncidents.AddRange(
            oldest,
            Intent(idle.Id, RunnerSlotIntentMarkers.KillGeneration + "server2:1", Now.AddMinutes(-20)),
            Intent(idle.Id, RunnerSlotIntentMarkers.Pending + "release:late", Now.AddMinutes(10)),
            Intent(held.Id, "closed:release", Now.AddMinutes(-30)));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AttentionStore(db);

        var debt = await store.LoadPendingReleaseDebtAsync(Now, default);
        debt.Keys.ShouldBe([idle.Id]);
        debt[idle.Id].Count.ShouldBe(2);
        debt[idle.Id].Kills.ShouldBe(1);
        debt[idle.Id].Oldest.Id.ShouldBe(oldest.Id);

        (await store.ListFailedTaskHeldSessionIdsAsync(
            [SessionStatus.Created, SessionStatus.Starting, SessionStatus.Running, SessionStatus.Stopping], default))
            .ShouldBe([held.Id]);
        (await store.LoadSessionsAsync([held.Id, idle.Id], default)).Keys.ShouldBe([held.Id, idle.Id], ignoreOrder: true);
        (await store.ListSessionsWithOpenTasksAsync([held.Id, idle.Id], default)).ShouldBe([held.Id]);
        (await store.ListUnownedSessionCandidatesAsync(Now, default)).Select(s => s.Id).ShouldBe([idle.Id]);
        (await store.LoadReleaseTasksAsync([failed.Id], default))[failed.Id]
            .ShouldBe(new AttentionReleaseTaskRow(failed.Id, null, failed.Attempt, AgentTaskStatus.Failed));
        (await store.LoadSessionKindsAsync([held.Id], default)).ShouldBe(new Dictionary<Guid, string> { [held.Id] = "Codex" });
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>CARD-2879: a refusal counts only while card and issue differ, on a live card of a board that is tracked.</summary>
    [Test]
    public async Task Refused_pushes_are_listed_only_while_card_and_issue_differ()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (tracked, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9001");
        var (off, _) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9002");
        (await db.Boards.FindAsync(tracked))!.TrackerKind = TrackerKind.GitHubIssues;
        var terminal = new BoardColumn
        {
            Id = Guid.NewGuid(), BoardId = tracked, StateKey = "shipped", Name = "Shipped", CardStatus = CardStatus.Backlog,
            ColumnOrder = 1, IsTerminal = true, CreatedAt = Now, UpdatedAt = Now,
        };
        db.BoardColumns.Add(terminal);
        await db.SaveChangesAsync();

        async Task AddAsync(string identifier, Guid board, CardStatus status, string? state, bool refused = true,
            bool archived = false, bool shipped = false)
        {
            var card = (await db.Cards.FindAsync(await Phase9Rows.AddCardAsync(db, board, identifier)))!;
            card.Status = status;
            card.ArchivedAt = archived ? Now : null;
            if (shipped)
                card.BoardColumnId = terminal.Id;
            db.ExternalIssueRefs.Add(new ExternalIssueRef
            {
                Id = Guid.NewGuid(), CardId = card.Id, TrackerKind = TrackerKind.GitHubIssues, ExternalId = "acme/app#" + identifier,
                ExternalKey = "#1", LastSyncedAt = Now, LastKnownExternalState = state,
                PushRefusedAt = refused ? Now : null, PushRefusal = refused ? "no permission" : null,
            });
            await db.SaveChangesAsync();
        }

        await AddAsync("done-open", tracked, CardStatus.Done, "open");
        await AddAsync("done-unknown", tracked, CardStatus.Done, null);
        await AddAsync("canceled-open", tracked, CardStatus.Canceled, "open");
        await AddAsync("shipped-open", tracked, CardStatus.Backlog, "open", shipped: true);
        await AddAsync("backlog-closed", tracked, CardStatus.Backlog, "closed");
        await AddAsync("done-closed", tracked, CardStatus.Done, "closed");
        await AddAsync("backlog-open", tracked, CardStatus.Backlog, "open");
        await AddAsync("not-refused", tracked, CardStatus.Done, "open", refused: false);
        await AddAsync("archived", tracked, CardStatus.Done, "open", archived: true);
        await AddAsync("tracker-off", off, CardStatus.Done, "open");
        db.ChangeTracker.Clear();

        var listed = await new AttentionStore(db).ListRefusedPushesAsync(default);

        listed.Select(r => r.Card.Identifier).ShouldBe(
            ["done-open", "done-unknown", "canceled-open", "shipped-open", "backlog-closed"], ignoreOrder: true);
        listed.ShouldAllBe(r => r.Card.BoardColumn != null);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    /// <summary>CARD-2879: a server from before the two columns writes links on the new schema without naming them.</summary>
    [Test]
    public async Task A_link_written_by_a_server_that_does_not_know_the_refusal_columns_is_stored()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var (_, cardId) = await Phase9Rows.BoardWithCardAsync(db, "CARD-9003");

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO "ExternalIssueRefs" ("Id", "CardId", "TrackerKind", "ExternalId", "ExternalKey", "Url", "RawPayloadJson",
                "LastSyncedAt", "Origin", "LastKnownExternalState", "LastRevisionSynced")
            VALUES ({Guid.NewGuid()}, {cardId}, 1, 'acme/app#1', '#1', '', {"{}"}::jsonb, {Now}, 0, 'open', 0)
            """);

        var issueRef = await db.ExternalIssueRefs.AsNoTracking().SingleAsync(r => r.CardId == cardId);
        (issueRef.PushRefusedAt, issueRef.PushRefusal).ShouldBe((null, null));
    }

    [Test]
    public async Task Transcript_windows_follow_the_like_floor_the_weak_arm_pages_and_the_phrase_probe()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now.AddHours(-1));
        db.AgentSessions.Add(session);
        TranscriptEntry Entry(long sequence, string kind, string? text) => new()
        {
            Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = sequence, Kind = kind, Text = text,
            CreatedAt = Now.AddSeconds(sequence),
        };
        db.TranscriptEntries.AddRange(
            Entry(1, TranscriptKinds.AssistantText, "before"),
            Entry(2, TranscriptKinds.UserPrompt, "please read brief"),
            Entry(3, TranscriptKinds.AssistantText, "I cannot read the file"),
            Entry(4, TranscriptKinds.ToolCall, "tool"),
            Entry(5, TranscriptKinds.UserPrompt, "next turn"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AttentionStore(db);

        (await store.ListStrongInputWindowAsync(session.Id, ["%r%e%a%d%"], default)).Select(r => r.Sequence)
            .ShouldBe([2L, 3L, 5L]);
        (await store.ListStrongInputWindowAsync(session.Id, ["%nomatch%"], default)).ShouldBeEmpty();
        var prompts = await store.ListWeakArmPromptsAsync(session.Id, default);
        prompts.Select(p => p.Sequence).ShouldBe([2L, 5L]);
        var receipt = new AttentionTranscriptRow(prompts[0].Sequence, prompts[0].Kind, "", prompts[0].At);
        (await store.ListWeakArmAssistantsAsync(session.Id, receipt, default)).Select(r => r.Text).ShouldBe(["I cannot read the file"]);
        (await store.ListWeakArmPhraseRowsAsync(session.Id, 0, ["CANNOT READ"], default)).Select(r => r.Sequence).ShouldBe([3L]);
        (await store.ListWeakArmFullWindowAsync(session.Id, receipt, default)).Select(r => r.Sequence).ShouldBe([2L, 3L, 5L]);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }
}
