using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Antiphon.Tests.TestHelpers.Ports;
using LibGit2Sharp;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

public partial class CardFileBoardLookupTests
{
    [Test]
    public Task C2143_Commit_only_refuses_staged_export() =>
        CheckPreCommitAsync(addAll: false);

    [Test]
    public Task C2143_Commit_all_refuses_staged_export() =>
        CheckPreCommitAsync(addAll: true);

    [Test]
    public Task C2143_Commit_all_refuses_untracked_export() =>
        CheckPreCommitAsync(addAll: true, stageExport: false);

    [Test]
    public Task C2143_Unavailable_change_list_refuses_commit() =>
        CheckPreCommitAsync(addAll: false, failStatus: true);

    [Test]
    public Task C2143_Unrelated_changes_can_commit_after_lookup_failure() =>
        CheckPreCommitAsync(addAll: true, unrelatedOnly: true);

    [Test]
    public async Task C2143_Invalid_pin_cannot_supply_a_Git_pattern()
    {
        using var scratch = new ScratchGitRepo("c2143");
        var probe = new PreCommitGit(false);
        var sweep = PrepareSweep(scratch.Path, probe, "le*se");
        var ct = TestContext.Current!.Execution.CancellationToken;
        var refusal = await Should.ThrowAsync<ConflictException>(() => sweep.SweepAsync(scratch.Path, ct));
        probe.TimedOut.ShouldBeTrue();
        refusal.Code.ShouldBe("unsafe_card_file_path");
    }

    private CardFilePreCommitSweep PrepareSweep(string root, PreCommitGit probe, string? slug)
    {
        var store = new InMemoryCardTaskFileStore();
        var project = Guid.NewGuid();
        store.Projects.Insert(new Project { Id = project, Name = "demo", LocalRepositoryPath = root });
        store.Boards.Insert(new Board
        {
            Id = Guid.NewGuid(), ProjectId = project, SyncCardFiles = false,
            Name = slug is null ? "lease" : "renamed", CardFilesDirectorySlug = slug,
            CardFilesRepositoryPath = slug is null ? null : root
        });
        var files = new CardTaskFileService(store, store.Database.OpenUnitOfWork(), new InMemorySetBasedWriter(store.Database),
            new CardTaskFileSyncGate(), probe, NullLogger<CardTaskFileService>.Instance, new CardFileTestRepository(),
            boardLookup: _lookup);
        return new CardFilePreCommitSweep(files.SweepRepositoryAsync);
    }

    private async Task CheckPreCommitAsync(bool addAll, bool stageExport = true, bool failStatus = false,
        bool unrelatedOnly = false)
    {
        const string export = "docs/cards/lease/INDEX.md";
        const string nested = "docs/cards/lease/nested/keep.md";
        const string notes = "notes.txt";
        var ct = TestContext.Current!.Execution.CancellationToken;
        using var scratch = new ScratchGitRepo("c2143");
        var root = scratch.Path;
        var path = unrelatedOnly ? nested : export;
        string original;
        using (var repo = new Repository(root))
        {
            var author = new Signature("Test", "test@example.invalid", DateTimeOffset.UtcNow);
            await File.WriteAllTextAsync(Path.Combine(root, ".gitignore"), "/docs/cards/*\n!/docs/cards/lease/\n", ct);
            Commands.Stage(repo, ".gitignore");
            original = repo.Commit("no exports", author, author).Sha;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            await File.WriteAllTextAsync(Path.Combine(root, path), "markdown", ct);
            await File.WriteAllTextAsync(Path.Combine(root, notes), "keep", ct);
            if (stageExport) Commands.Stage(repo, path);
            if (!addAll) Commands.Stage(repo, notes);
            (repo.Index[path] is not null).ShouldBe(stageExport);
        }

        var probe = new PreCommitGit(failStatus);
        var sweep = PrepareSweep(root, probe, stageExport ? "lease" : null);
        async Task CommitAsync()
        {
            if (addAll)
            {
                var git = new GitService(NullLogger<GitService>.Instance, _lookup, sweep);
                (await git.CommitAllChangesAsync(root, "notes", ct)).ShouldBeTrue();
            }
            else
            {
                var git = new GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance, cardFiles: _lookup, preCommit: sweep);
                var commit = await git.CommitOnlyAsync(root, null, "notes", [], ct);
                commit.Code.ShouldBe(0, commit.Stderr);
            }
        }

        ConflictException? refusal = null;
        try { await CommitAsync(); }
        catch (ConflictException ex) { refusal = ex; }
        probe.TimedOut.ShouldBeTrue();
        if (!unrelatedOnly)
        {
            using (var first = new Repository(root))
            {
                first.Head.Tip.Tree[export].ShouldBeNull();
                first.Head.Tip.Sha.ShouldBe(original);
                (first.Index[export] is not null).ShouldBe(stageExport);
                (first.Index[notes] is not null).ShouldBe(!addAll);
            }
            refusal.ShouldNotBeNull().Code.ShouldBe("card_file_cleanup_required");
            (await File.ReadAllTextAsync(Path.Combine(root, notes), ct)).ShouldBe("keep");
            (await File.ReadAllTextAsync(Path.Combine(root, export), ct)).ShouldBe("markdown");
            await CommitAsync();
        }
        else refusal.ShouldBeNull();

        using var final = new Repository(root);
        final.Head.Tip.Parents.Single().Sha.ShouldBe(original);
        ((Blob)final.Head.Tip.Tree[notes].Target).GetContentText().ShouldBe("keep");
        final.Head.Tip.Tree[export].ShouldBeNull();
        final.Index[export].ShouldBeNull();
        File.Exists(Path.Combine(root, export)).ShouldBeFalse();
        if (unrelatedOnly) final.Head.Tip.Tree[nested].ShouldNotBeNull();
    }

    private sealed class PreCommitGit(bool failStatus) : GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance)
    {
        public bool TimedOut { get; private set; }

        protected internal override Task<(int Code, string Stdout, string Stderr)> RunAsync(
            string workingDirectory, CancellationToken ct, params string[] args)
        {
            if (!TimedOut && args.Contains("--show-toplevel"))
            {
                TimedOut = true;
                return Task.FromResult((-1, "", "timeout"));
            }
            if (failStatus && args.Contains("status")) return Task.FromResult((-1, "", "unavailable"));
            return base.RunAsync(workingDirectory, ct, args);
        }
    }
}
