using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

/// <summary>
/// <see cref="DeliverableBundleService"/>'s card read over an in-memory <see cref="IDeliverableBundleStore"/> (CARD-1729
/// Phase 9): a settling caller's store names the sources zip after the card's identifier, read once for the task's card;
/// a task without a card, or a build without a store, reads nothing and names it after the task's short id. A shared
/// workspace with no git base takes no git call. DeliverableBundleServiceTests and C0824RefOnlyDeliverableTests keep the
/// git-backed and ref-only cases; Phase9DeliverableBundleStoreTests covers the read on PostgreSQL.
/// </summary>
[Category("Unit")]
public sealed class DeliverableBundleServiceUnitTests
{
    private const string Report = "Wrote `docs/notes/a.md` `docs/notes/b.md` `docs/notes/c.md` `docs/notes/d.md` "
        + "`docs/notes/e.md` `docs/notes/f.md`.";

    [Test]
    public async Task The_sources_zip_is_named_after_the_card_identifier_read_from_the_store()
    {
        using var workspace = new TempDir();
        var task = NewTask(workspace.Path, cardId: Guid.NewGuid());
        var store = new FakeStore { Identifier = "CARD-0042" };

        await Service().TryBuildAsync(task, Report, store, default);

        store.Reads.ShouldBe([task.CardId!.Value]);
        Path.GetFileName(DeliverableBundleService.ListAttachableFiles(task).ShouldHaveSingleItem())
            .ShouldBe("CARD-0042-notes-sources.zip");
    }

    [Test]
    public async Task No_card_or_no_store_reads_nothing_and_names_the_zip_after_the_task()
    {
        using var workspace = new TempDir();
        var store = new FakeStore { Identifier = "CARD-0042" };
        var cardless = NewTask(workspace.Path, cardId: null);
        await Service().TryBuildAsync(cardless, Report, store, default);
        var storeless = NewTask(workspace.Path, cardId: Guid.NewGuid());
        await Service().TryBuildAsync(storeless, Report, store: null, default);

        store.Reads.ShouldBeEmpty();
        foreach (var task in new[] { cardless, storeless })
            Path.GetFileName(DeliverableBundleService.ListAttachableFiles(task).ShouldHaveSingleItem())
                .ShouldBe(DelegationReportFormatter.Short(task.Id) + "-notes-sources.zip");
    }

    private static DeliverableBundleService Service() =>
        new(null!, Options.Create(new DeliverablesSettings()), NullLogger<DeliverableBundleService>.Instance);

    private static AgentTask NewTask(string dir, Guid? cardId)
    {
        var notes = Path.Combine(dir, "docs", "notes");
        Directory.CreateDirectory(notes);
        foreach (var name in new[] { "a", "b", "c", "d", "e", "f" })
            File.WriteAllText(Path.Combine(notes, name + ".md"), "# " + name + "\n");
        return new AgentTask
        {
            Id = Guid.NewGuid(), Title = "Docs task", Goal = "Write.", Role = AgentTaskRole.Docs,
            Status = AgentTaskStatus.Succeeded, Workspace = WorkspaceMode.Shared, WorkingDirectory = dir, RepoPath = dir,
            CardId = cardId,
        };
    }

    private sealed class FakeStore : IDeliverableBundleStore
    {
        public string? Identifier { get; init; }
        public List<Guid> Reads { get; } = [];

        public Task<string?> FindCardIdentifierAsync(Guid cardId, CancellationToken ct)
        {
            Reads.Add(cardId);
            return Task.FromResult(Identifier);
        }

        public ITaskWorkspaceContextStore Workspaces => throw new InvalidOperationException("A shared task has no ref-only source.");
        public IUnitOfWork Work => throw new InvalidOperationException("A shared task has no ref-only source.");
        public IRowLocks RowLocks => throw new InvalidOperationException("A shared task has no ref-only source.");
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("antiphon-bundle-unit").FullName;

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch (IOException) { }
        }
    }
}
