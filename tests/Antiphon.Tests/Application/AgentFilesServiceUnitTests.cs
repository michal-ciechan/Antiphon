using System.Data;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="AgentFilesService"/>'s section marks over an in-memory <see cref="IAgentFilesStore"/> and unit of work (CARD-1729
/// Phase 9): a batch reads the tracked marks of the normalized path, clears a null hash, updates and adds the rest and saves
/// once; a missing agent reads and saves nothing; the listing reads the normalized path. Phase9AgentFilesStoreTests covers the
/// queries; the file listing and the git arm are covered by TaskProgressPolicyFileArmTests and the review-loop host tests.
/// </summary>
[Category("Unit")]
public sealed class AgentFilesServiceUnitTests
{
    [Test]
    public async Task A_section_batch_clears_updates_and_adds_marks_and_saves_once()
    {
        var agentId = Guid.NewGuid();
        var store = new FakeStore(agentId);
        var kept = new FileSectionReview { Id = Guid.NewGuid(), AgentId = agentId, Path = "docs/a.md", SectionKey = "s1", ContentHash = "old" };
        var cleared = new FileSectionReview { Id = Guid.NewGuid(), AgentId = agentId, Path = "docs/a.md", SectionKey = "s2", ContentHash = "old" };
        store.Sections.AddRange([kept, cleared]);
        var work = new CountingWork();

        var touched = await Service(store, work).MarkSectionsAsync(agentId,
            new MarkSectionReviewsRequest(@"docs\a.md", [new("s1", "new"), new("s2", null), new("s3", "h3"), new(" ", "ignored")]), default);

        touched.ShouldBe(3);
        kept.ContentHash.ShouldBe("new");
        store.Removed.ShouldBe([cleared]);
        var added = store.Added.ShouldHaveSingleItem();
        (added.AgentId, added.Path, added.SectionKey, added.ContentHash).ShouldBe((agentId, "docs/a.md", "s3", "h3"));
        work.Saves.ShouldBe(1);
        store.Calls.ShouldBe([$"exists {agentId}", $"tracked-sections {agentId} docs/a.md"]);
    }

    [Test]
    public async Task A_missing_agent_reads_and_saves_nothing_and_the_listing_reads_the_normalized_path()
    {
        var agentId = Guid.NewGuid();
        var store = new FakeStore(agentId);
        var work = new CountingWork();
        var missing = Guid.NewGuid();

        (await Service(store, work).MarkSectionsAsync(missing, new MarkSectionReviewsRequest("a.md", [new("s1", "h")]), default)).ShouldBe(0);
        (await Service(store, work).GetSectionReviewsAsync(missing, "a.md", default)).ShouldBeNull();
        (await Service(store, work).GetSectionReviewsAsync(agentId, @"docs\a.md", default)).ShouldBeEmpty();

        work.Saves.ShouldBe(0);
        store.Calls.ShouldBe([$"exists {missing}", $"exists {missing}", $"exists {agentId}", $"sections {agentId} docs/a.md"]);
    }

    private static AgentFilesService Service(FakeStore store, CountingWork work) =>
        new(store, work, null!, null!, NullLogger<AgentFilesService>.Instance);

    private sealed class FakeStore(Guid agentId) : IAgentFilesStore
    {
        public List<string> Calls { get; } = [];
        public List<FileSectionReview> Sections { get; } = [];
        public List<FileSectionReview> Added { get; } = [];
        public List<FileSectionReview> Removed { get; } = [];

        public Task<Agent?> FindAgentAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<bool> AgentExistsAsync(Guid id, CancellationToken ct) { Calls.Add($"exists {id}"); return Task.FromResult(id == agentId); }
        public Task<Dictionary<string, FileReviewState>> FileMarksAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dictionary<string, FileReviewState>> TrackedFileMarksAsync(Guid id, CancellationToken ct) => throw new NotSupportedException();
        public void AddFileMark(FileReviewState row) => throw new NotSupportedException();
        public void RemoveFileMark(FileReviewState row) => throw new NotSupportedException();

        public Task<List<SectionReviewDto>> SectionMarksAsync(Guid id, string normalized, CancellationToken ct)
        {
            Calls.Add($"sections {id} {normalized}");
            return Task.FromResult(Sections.Where(s => s.AgentId == id && s.Path == normalized).OrderBy(s => s.SectionKey)
                .Select(s => new SectionReviewDto(s.SectionKey, s.ContentHash, s.UpdatedAt)).ToList());
        }

        public Task<Dictionary<string, FileSectionReview>> TrackedSectionMarksAsync(Guid id, string normalized, CancellationToken ct)
        {
            Calls.Add($"tracked-sections {id} {normalized}");
            return Task.FromResult(Sections.Where(s => s.AgentId == id && s.Path == normalized).ToDictionary(s => s.SectionKey, StringComparer.Ordinal));
        }

        public void AddSectionMark(FileSectionReview row) => Added.Add(row);
        public void RemoveSectionMark(FileSectionReview row) => Removed.Add(row);
        public Task<List<string?>> FileToolInputsAsync(Guid sessionId, DateTime? since, CancellationToken ct) => throw new NotSupportedException();
        public Task<List<AgentFileToolCallRow>> FileToolCallsAsync(Guid sessionId, DateTime? since, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class CountingWork : IUnitOfWork
    {
        public int Saves { get; private set; }
        public bool InTransaction => false;
        public Task<ITransactionScope> BeginAsync(CancellationToken ct, IsolationLevel? isolation = null, bool joinExisting = true) =>
            throw new InvalidOperationException("no transaction expected");
        public Task SaveAsync(CancellationToken ct) { Saves++; return Task.CompletedTask; }
        public Task<SaveOutcome> TrySaveAsync(CancellationToken ct, bool captureConcurrencyConflict = true) =>
            throw new InvalidOperationException("no TrySave expected");
        public void Discard() { }
    }
}
