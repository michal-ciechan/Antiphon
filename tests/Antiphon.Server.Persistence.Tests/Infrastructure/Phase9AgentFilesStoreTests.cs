using Antiphon.Server.Application.Dtos;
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
/// CARD-1729 Phase 9: <see cref="AgentFilesStore"/>, the Files review surface's reads and mark writes, against PostgreSQL. The
/// marks are read untracked for the listing and tracked for the upsert; the tool-call reads keep only the session's file tools
/// with an input, after the baseline when one is given.
/// </summary>
[Category("Integration")]
public sealed class Phase9AgentFilesStoreTests
{
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    [Test]
    public async Task Agents_and_marks_are_read_untracked_or_tracked_and_the_mark_writes_are_saved_by_the_unit_of_work()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var agent = new Agent { Id = Guid.NewGuid(), Name = "files", Slug = "files", WorkingDirectory = "/w", CreatedAt = Now, UpdatedAt = Now };
        var other = new Agent { Id = Guid.NewGuid(), Name = "other", Slug = "other", CreatedAt = Now, UpdatedAt = Now };
        db.Agents.AddRange(agent, other);
        db.FileReviewStates.AddRange(Mark(agent.Id, "a.cs"), Mark(agent.Id, "b.cs"), Mark(other.Id, "a.cs"));
        db.FileSectionReviews.AddRange(Section(agent.Id, "a.md", "s2"), Section(agent.Id, "a.md", "s1"), Section(agent.Id, "b.md", "s1"),
            Section(other.Id, "a.md", "s1"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentFilesStore(db);

        (await store.FindAgentAsync(agent.Id, default))!.WorkingDirectory.ShouldBe("/w");
        (await store.FindAgentAsync(Guid.NewGuid(), default)).ShouldBeNull();
        (await store.AgentExistsAsync(agent.Id, default)).ShouldBeTrue();
        (await store.AgentExistsAsync(Guid.NewGuid(), default)).ShouldBeFalse();
        (await store.FileMarksAsync(agent.Id, default)).Keys.Order().ShouldBe(["a.cs", "b.cs"]);
        (await store.SectionMarksAsync(agent.Id, "a.md", default)).Select(s => s.Key).ShouldBe(["s1", "s2"]);
        db.ChangeTracker.Entries().ShouldBeEmpty();

        var marks = await store.TrackedFileMarksAsync(agent.Id, default);
        marks.Count.ShouldBe(2);
        db.ChangeTracker.Entries().Count().ShouldBe(2);
        store.RemoveFileMark(marks["a.cs"]);
        store.AddFileMark(Mark(agent.Id, "c.cs"));
        var sections = await store.TrackedSectionMarksAsync(agent.Id, "a.md", default);
        sections.Keys.Order().ShouldBe(["s1", "s2"]);
        sections.ContainsKey("S1").ShouldBeFalse();
        store.RemoveSectionMark(sections["s2"]);
        store.AddSectionMark(Section(agent.Id, "a.md", "s3"));
        await new EfUnitOfWork(db).SaveAsync(default);
        db.ChangeTracker.Clear();

        (await store.FileMarksAsync(agent.Id, default)).Keys.Order().ShouldBe(["b.cs", "c.cs"]);
        (await store.SectionMarksAsync(agent.Id, "a.md", default)).Select(s => s.Key).ShouldBe(["s1", "s3"]);
    }

    [Test]
    public async Task Tool_call_reads_keep_the_sessions_file_tools_with_an_input_after_the_baseline()
    {
        await using var schema = await TestDbFixture.CreateIsolatedSchemaAsync();
        await using var db = new AppDbContext(TestDbFixture.CreateDbContextOptions(schema.ConnectionString));
        var session = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        var other = Phase9Rows.Session(AgentKind.ClaudeCode, SessionStatus.Running, Now);
        db.AgentSessions.AddRange(session, other);
        db.TranscriptEntries.AddRange(
            Call(session.Id, 1, "Write", "{\"file_path\":\"/w/old.cs\"}", Now.AddMinutes(-10)),
            Call(session.Id, 2, "Edit", "{\"file_path\":\"/w/new.cs\"}", Now),
            Call(session.Id, 3, "NotebookEdit", "{\"notebook_path\":\"/w/n.ipynb\"}", Now),
            Call(session.Id, 4, "Read", "{\"file_path\":\"/w/read.cs\"}", Now),
            Call(session.Id, 5, "Write", null, Now),
            Call(other.Id, 1, "Write", "{\"file_path\":\"/w/other.cs\"}", Now));
        db.TranscriptEntries.Add(new TranscriptEntry { Id = Guid.NewGuid(), AgentSessionId = session.Id, Sequence = 6, Kind = TranscriptKinds.AssistantText, ToolName = "Write", ToolInput = "{}", CreatedAt = Now });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var store = new AgentFilesStore(db);

        (await store.FileToolInputsAsync(session.Id, null, default)).Count.ShouldBe(3);
        (await store.FileToolInputsAsync(session.Id, Now.AddMinutes(-1), default)).Order()
            .ShouldBe(["{\"file_path\":\"/w/new.cs\"}", "{\"notebook_path\":\"/w/n.ipynb\"}"]);
        var calls = await store.FileToolCallsAsync(session.Id, Now.AddMinutes(-1), default);
        calls.Select(c => c.CreatedAt).Distinct().ShouldBe([Now]);
        calls.Count.ShouldBe(2);
        (await store.FileToolCallsAsync(session.Id, null, default)).Count.ShouldBe(3);
        db.ChangeTracker.Entries().ShouldBeEmpty();
    }

    private static FileReviewState Mark(Guid agentId, string path) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, Path = path, ContentHash = "h", Level = FileReviewLevel.Viewed, UpdatedAt = Now,
    };

    private static FileSectionReview Section(Guid agentId, string path, string key) => new()
    {
        Id = Guid.NewGuid(), AgentId = agentId, Path = path, SectionKey = key, ContentHash = "h", UpdatedAt = Now,
    };

    private static TranscriptEntry Call(Guid sessionId, long sequence, string tool, string? input, DateTime at) => new()
    {
        Id = Guid.NewGuid(), AgentSessionId = sessionId, Sequence = sequence, Kind = TranscriptKinds.ToolCall, ToolName = tool,
        ToolInput = input, CreatedAt = at,
    };
}
