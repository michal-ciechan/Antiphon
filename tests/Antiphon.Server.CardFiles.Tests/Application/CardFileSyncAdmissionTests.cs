using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Antiphon.Tests.TestHelpers.Ports;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public sealed class CardFileSyncAdmissionTests
{
    private const string Old = "docs/cards/lease/old.md";
    private const string CardPath = "docs/cards/lease/CARD-0001-demo.md";
    private const string IndexPath = "docs/cards/lease/INDEX.md";
    private const string Removal = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Publication = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string Busy = "409 card_file_sync_running";
    private static CancellationToken Ct => TestContext.Current!.Execution.CancellationToken;

    [Test]
    public async Task C2143_Timeout_blocks_pin_and_files()
    {
        using var w = new World();
        var before = w.Snapshot();
        w.Git.Next = Fault.Timeout;
        using (await w.HoldAsync(w.A))
        {
            var refused = await w.SyncAsync();
            w.Git.Injected.ShouldBe(Fault.Timeout);
            w.Pins.ShouldBe(((string?)null, (string?)null));
            w.NoEffects(before);
            w.Unavailable(refused);
            w.Git.CheckIdentity(w.Child);
        }
        await w.CheckReleasedAsync();

        var retry = await w.SyncAsync();
        w.CheckWritten(retry);
        w.Files.Roots.Distinct().Single().ShouldBe(w.Child);
        w.Files.Effects.Take(2).ToArray().ShouldBe(new[] { "temporary", $"delete {Old}" });
        w.Files.Effects.Skip(2).Order().ToArray().ShouldBe(new[] { $"write {CardPath}", $"write {IndexPath}" });
        w.Pins.ShouldBe((w.Child, "lease"));
        w.Lookup.Generation.ShouldBe(1L);
        retry.CommitSkipReason.ShouldBe("autocommit_disabled");
        retry.CommitSha.ShouldBeNull();
        w.Git.CheckIdentity(w.Child, w.Child);
        await w.CheckReleasedAsync();
    }

    [Test]
    public async Task C2143_Miss_cannot_admit_late_checkout()
    {
        foreach (var unborn in new[] { false, true })
        {
            using var w = new World();
            w.Files.Unborn = unborn;
            w.Git.Next = Fault.Miss;
            var before = w.Snapshot();
            using (await w.HoldAsync(w.A))
            {
                var result = await w.SyncAsync();
                w.Git.Injected.ShouldBe(Fault.Miss);
                w.Files.Effects.ShouldBeEmpty();
                w.NoEffects(before);
                w.Unavailable(result);
                w.Git.CheckIdentity(w.Child);
            }
            await w.CheckReleasedAsync();
        }
    }

    [Test]
    public async Task C2143_Fault_blocks_sweep_cleanup()
    {
        const string staged = "docs/cards/lease/staged.md";
        const string retired = "docs/cards/lease/retired.md";
        using var w = new World(pinned: true, optedIn: false, autoCommit: true);
        w.Files.Index[staged] = "staged";
        w.Files.Index[retired] = w.Files.Head[retired] = "retired";
        w.Git.Next = Fault.Io;
        var entry = (await w.Store.ListOwnershipAsync(Ct)).Single();
        var before = w.Snapshot();
        using (await w.HoldAsync(w.A))
        {
            var first = (await w.Service.SyncAllAsync(ct: Ct)).Single();
            w.Git.Injected.ShouldBe(Fault.Io);
            w.Files.Effects.ShouldBeEmpty();
            w.NoEffects(before);
            w.Unavailable(first);
            w.Lookup.NeedsInspection(entry).ShouldBeTrue();
            w.Git.CheckIdentity(w.Child);
        }
        await w.CheckReleasedAsync();

        var retry = (await w.Service.SyncAllAsync(ct: Ct)).Single();
        w.Files.Effects.ToArray().ShouldBe(new[] { "temporary", $"delete {Old}", $"unstage {staged}", $"remove {retired}" });
        w.Files.Working.ShouldBeEmpty();
        w.Files.Index.ShouldBeEmpty();
        w.Files.Head.ShouldBeEmpty();
        (retry.Written, retry.Deleted, retry.Unchanged).ShouldBe((0, 1, 0));
        retry.Error.ShouldBeNull();
        retry.CommitSha.ShouldBe(Removal);
        retry.Policy.RemovalPending.ShouldBeFalse();
        w.Lookup.NeedsInspection(entry).ShouldBeFalse();
        w.Git.CheckIdentity(w.Child, w.Child);
        await w.CheckReleasedAsync();
    }

    [Test]
    public async Task C2143_Pinned_child_contends_on_parent()
    {
        using var pin = new World();
        pin.Diverge();
        using var child = new World();
        child.SetProjectPath(child.CreateBChild());
        using var direct = new World();
        direct.SetProjectPath(Directory.CreateDirectory(direct.B).FullName);
        var cases = new[] { pin, child, direct };
        var before = cases.Select(w => w.Snapshot()).ToArray();
        var outcomes = new List<string>();
        foreach (var w in cases)
        {
            using var held = await w.HoldAsync(w.B);
            outcomes.Add(await w.OutcomeAsync());
        }

        outcomes.ToArray().ShouldBe(new[] { Busy, Busy, Busy });
        foreach (var (w, state) in cases.Zip(before))
        {
            w.NoEffects(state);
            w.Git.CheckIdentity(w == direct ? w.B : w.BChild);
            await w.CheckReleasedAsync();
        }
    }

    [Test]
    public async Task C2143_Leases_span_reconciliation()
    {
        using var w = new World(autoCommit: true);
        w.Diverge();
        w.Files.Index[Old] = w.Files.Head[Old] = "old";
        var result = await w.SyncAsync();

        var probes = w.Files.Probes;
        probes.First().Phase.ShouldBe("inspect");
        probes.First().BFree.ShouldBeFalse();
        probes.Select(p => p.Phase).ToArray().ShouldBe(new[] { "inspect", "remove", "write", "write", "publish", "inspect" });
        foreach (var probe in probes)
            (probe.ProjectFree, probe.AFree, probe.BFree).ShouldBe((false, true, false));
        w.Files.Roots.Distinct().Single().ShouldBe(w.BChild);
        w.Files.Directories.Distinct().Single().ShouldBe(Path.Combine(w.BChild, "docs", "cards", "lease"));
        w.Files.Effects.Take(3).ToArray().ShouldBe(new[] { "temporary", $"delete {Old}", $"remove {Old}" });
        w.Files.Effects.Skip(3).Take(2).Order().ToArray().ShouldBe(new[] { $"write {CardPath}", $"write {IndexPath}" });
        w.Files.Effects.Last().ShouldBe($"publish {CardPath},{IndexPath}");
        w.Files.Effects.Count.ShouldBe(6);
        w.CheckWritten(result);
        foreach (var tree in new[] { w.Files.Index, w.Files.Head })
        {
            tree.Count.ShouldBe(2);
            foreach (var (path, bytes) in w.Files.Working)
                tree[path].ShouldBe(Encoding.UTF8.GetString(bytes).ReplaceLineEndings("\n"));
        }
        result.CommitSha.ShouldBe(Publication);
        result.Policy.Eligible.ShouldBeTrue();
        result.Policy.RemovalPending.ShouldBeFalse();
        result.Policy.RepositoryPath.ShouldBe(w.BChild);
        w.Git.CheckIdentity(w.BChild);
        w.Git.Membership.Single().ShouldBe(w.BChild);
        await w.CheckReleasedAsync();
    }

    [Test]
    public async Task C2143_Routing_change_refuses()
    {
        using var pin = new World(pinned: true);
        var newPath = pin.CreateBChild();
        using var project = new World(pinned: true);
        var newId = project.AddProject(project.Child);
        string? pinState = null, projectState = null;
        pin.Files.OnRoot = () =>
        {
            pin.Store.Boards.Edit(pin.BoardId, b => b.CardFilesRepositoryPath = newPath);
            pinState = pin.Snapshot();
        };
        project.Files.OnRoot = () =>
        {
            project.Store.Boards.Edit(project.BoardId, b => b.ProjectId = newId);
            projectState = project.Snapshot();
        };

        var changedPin = await pin.SyncAsync();
        var changedProject = await project.SyncAsync();
        pinState.ShouldNotBeNull();
        projectState.ShouldNotBeNull();
        (pin.Files.Effects.Any(), project.Files.Effects.Any()).ShouldBe((false, false));
        pin.NoEffects(pinState);
        project.NoEffects(projectState);
        pin.Unavailable(changedPin);
        project.Unavailable(changedProject);
        foreach (var w in new[] { pin, project })
        {
            w.Git.CheckIdentity(w.Child);
            await w.CheckReleasedAsync();
        }
    }

    [Test]
    public async Task C2143_Policy_is_current()
    {
        using var w = new World(pinned: true, autoCommit: true);
        w.Files.Working.Clear();
        w.Files.OnRoot = () => w.Store.Boards.Edit(w.BoardId, b => b.SyncCardFiles = false);
        var result = await w.SyncAsync();

        w.Store.Boards.Snapshot().Single().SyncCardFiles.ShouldBeFalse();
        result.Written.ShouldBe(0);
        result.WriteSkipReason.ShouldBe("board_not_opted_in");
        result.Error.ShouldBeNull();
        result.CommitSha.ShouldBeNull();
        w.Files.Effects.Where(e => e != "temporary").ShouldBeEmpty();
        w.Files.Working.ShouldBeEmpty();
        w.Git.CheckIdentity(w.Child);
        await w.CheckReleasedAsync();
    }

    [Test]
    public async Task C2143_Dry_run_keeps_projection()
    {
        using var w = new World();
        var before = w.Snapshot();
        w.Gate.NoteSkipReason(w.BoardId, w.Child, "sentinel").ShouldBeTrue();
        var free = await w.SyncAsync(dryRun: true);
        w.Files.Effects.ShouldBeEmpty();
        CheckPreview(free);
        w.NoEffects(before);
        w.Gate.NoteSkipReason(w.BoardId, w.Child, "sentinel").ShouldBeFalse();

        using (await w.HoldAsync(w.A))
        {
            w.Git.Next = Fault.Timeout;
            var timeout = await w.SyncAsync(dryRun: true);
            w.Git.Injected.ShouldBe(Fault.Timeout);
            CheckPreview(timeout);
            w.NoEffects(before);
            (await w.OutcomeAsync(dryRun: true)).ShouldBe(Busy);
        }
        w.NoEffects(before);
        w.Gate.NoteSkipReason(w.BoardId, w.Child, "sentinel").ShouldBeFalse();
        w.Git.CheckIdentity(w.Child, w.Child, w.Child);
        await w.CheckReleasedAsync();

        using var pin = new World();
        pin.Diverge();
        var pinned = pin.Snapshot();
        using (await pin.HoldAsync(pin.A))
            (await pin.OutcomeAsync(dryRun: true)).ShouldBe(Busy);
        pin.NoEffects(pinned);
        pin.Git.CheckIdentity(pin.A);
        await pin.CheckReleasedAsync();

        using var clean = new World(pinned: true, optedIn: false);
        clean.Files.Working.Clear();
        var empty = clean.Snapshot();
        var entry = (await clean.Store.ListOwnershipAsync(Ct)).Single();
        var preview = await clean.SyncAsync(dryRun: true);
        preview.Policy.RemovalPending.ShouldBeFalse();
        clean.Lookup.NeedsInspection(entry).ShouldBeTrue();
        clean.NoEffects(empty);
        await clean.CheckReleasedAsync();

        static void CheckPreview(CardFileSyncBoardResult result)
        {
            result.DryRun.ShouldBeTrue();
            (result.Written, result.Deleted, result.Unchanged).ShouldBe((2, 1, 0));
            result.CommitSkipReason.ShouldBe("dry_run");
            result.CommitSha.ShouldBeNull();
            result.Error.ShouldBeNull();
        }
    }

    [Test]
    public async Task C2143_Admission_exits_release()
    {
        using (var w = new World())
        {
            var before = w.Snapshot();
            using (await w.Gate.EnterProjectAsync(w.ProjectId, false, Ct) ?? throw new InvalidOperationException())
                (await w.OutcomeAsync()).ShouldBe(Busy);
            w.NoEffects(before);
            await w.CheckReleasedAsync();
        }

        foreach (var atLookup in new[] { true, false })
        {
            using var w = new World();
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            if (atLookup) w.Git.Next = Fault.Cancel;
            else w.Files.OnInspect = cancellation.Cancel;
            w.Git.OnCancel = cancellation.Cancel;
            var before = w.Snapshot();
            await Should.ThrowAsync<OperationCanceledException>(() => w.Service.SyncBoardAsync(w.BoardId, ct: cancellation.Token));
            cancellation.IsCancellationRequested.ShouldBeTrue();
            if (atLookup) w.Git.Injected.ShouldBe(Fault.Cancel);
            else
            {
                var probe = w.Files.Probes.Single();
                (probe.ProjectFree, probe.AFree).ShouldBe((false, false));
            }
            await w.CheckReleasedAsync();
            w.NoEffects(before);
        }

        foreach (var exit in new[] { "disabled", "missing", "pathless", "absent", "negative", "unsafe" })
        {
            using var w = new World(enabled: exit != "disabled");
            if (exit == "pathless") w.SetProjectPath(null);
            if (exit == "absent") w.SetProjectPath(Path.Combine(w.A, "absent"));
            w.Git.NonRepository = exit == "negative";
            w.Files.Unsafe = exit == "unsafe";
            var before = w.Snapshot();
            if (exit == "disabled") (await w.OutcomeAsync()).ShouldBe("409 card_file_sync_disabled");
            else if (exit == "missing") (await w.OutcomeAsync(missing: true)).ShouldBe("404 not_found");
            else if (exit == "unsafe") (await w.OutcomeAsync()).ShouldBe("409 unsafe_card_file_path");
            else
            {
                var result = await w.SyncAsync();
                var pathless = exit == "pathless";
                result.WriteSkipReason.ShouldBe(pathless ? "no_repository_path" : "not_a_git_repository");
                result.Policy.Reason.ShouldBe(result.WriteSkipReason);
                result.Policy.RemovalPending.ShouldBe(!pathless);
                if (!pathless)
                {
                    result.Warnings.ShouldContain("card_file_cleanup_status_unknown");
                    result.Warnings.ShouldContain("card_file_cleanup_required");
                }
                if (exit == "negative") w.Git.Membership.Single().ShouldBe(w.Child);
            }
            w.NoEffects(before);
            await w.CheckReleasedAsync();
        }
    }

    private sealed class World : IDisposable
    {
        private readonly long _start = Stopwatch.GetTimestamp();
        private readonly DirectoryInfo _tree = Directory.CreateTempSubdirectory("c2143-");
        private readonly long _ready;
        public string A => Path.Combine(_tree.FullName, "A");
        public string B => Path.Combine(_tree.FullName, "B");
        public string Child => Path.Combine(A, "child");
        public string BChild => Path.Combine(B, "child");
        public Guid ProjectId { get; }
        public Guid BoardId { get; } = Guid.NewGuid();
        public InMemoryCardTaskFileStore Store { get; } = new();
        public CardTaskFileSyncGate Gate { get; } = new();
        public CardFileBoardLookup Lookup { get; } = new();
        public GitProbe Git { get; }
        public Repository Files { get; }
        public CardTaskFileService Service { get; }

        public World(bool pinned = false, bool optedIn = true, bool autoCommit = false, bool enabled = true)
        {
            Directory.CreateDirectory(Child);
            // A sweep looks on the disk for a checkout before it asks the git port.
            Directory.CreateDirectory(Path.Combine(A, ".git"));
            ProjectId = AddProject(Child);
            Store.Boards.Insert(new Board
            {
                Id = BoardId, Name = "lease", ProjectId = ProjectId, SyncCardFiles = optedIn,
                CardFilesDirectorySlug = pinned ? "lease" : null, CardFilesRepositoryPath = pinned ? Child : null
            });
            Store.Cards.Insert(new Card
            {
                Id = Guid.NewGuid(), BoardId = BoardId, BoardColumnId = Guid.NewGuid(),
                Identifier = "CARD-0001", Title = "Demo", LabelsJson = "[]", CardFileVisibility = CardFileVisibility.Inherit
            });
            Git = new(this);
            Files = new(this);
            Service = new(Store, Store.Database.OpenUnitOfWork(), new InMemorySetBasedWriter(Store.Database),
                Gate, Git, NullLogger<CardTaskFileService>.Instance, Files,
                Options.Create(new CardFileSyncSettings { Enabled = enabled, AutoCommit = autoCommit }), Lookup);
            _ready = Stopwatch.GetTimestamp();
        }

        public Guid AddProject(string path)
        {
            var id = Guid.NewGuid();
            Store.Projects.Insert(new Project
            {
                Id = id, Name = "demo", LocalRepositoryPath = path, RepositoryVisibility = RepositoryVisibility.Private
            });
            return id;
        }

        public void SetProjectPath(string? path) => Store.Projects.Edit(ProjectId, p => p.LocalRepositoryPath = path);
        public string CreateBChild() => Directory.CreateDirectory(BChild).FullName;

        public void Diverge()
        {
            SetProjectPath(A);
            var pin = CreateBChild();
            Store.Boards.Edit(BoardId, b => { b.CardFilesRepositoryPath = pin; b.CardFilesDirectorySlug = "lease"; });
        }

        public Task<CardFileSyncBoardResult> SyncAsync(bool dryRun = false) =>
            Service.SyncBoardAsync(BoardId, dryRun, Ct);

        public async Task<string> OutcomeAsync(bool dryRun = false, bool missing = false)
        {
            try
            {
                var result = await Service.SyncBoardAsync(missing ? Guid.NewGuid() : BoardId, dryRun, Ct);
                return result.WriteSkipReason ?? $"written={result.Written} deleted={result.Deleted}";
            }
            catch (HttpException ex) { return $"{ex.StatusCode} {ex.Code}"; }
        }

        public async Task<IDisposable> HoldAsync(string root) =>
            await Gate.EnterRepositoryAsync(root, false, Ct) ?? throw new InvalidOperationException("Holder refused");

        public async Task<bool> ProjectFreeAsync()
        {
            using var lease = await Gate.EnterProjectAsync(ProjectId, false, Ct);
            return lease is not null;
        }

        public async Task<bool> FreeAsync(string root)
        {
            using var lease = await Gate.EnterRepositoryAsync(root, false, Ct);
            return lease is not null;
        }

        public async Task CheckReleasedAsync()
        {
            (await FreeAsync(A)).ShouldBeTrue();
            (await FreeAsync(B)).ShouldBeTrue();
            (await ProjectFreeAsync()).ShouldBeTrue();
            Git.Unexpected.ShouldBeEmpty();
        }

        public (string? Path, string? Slug) Pins
        {
            get
            {
                var board = Store.Boards.Snapshot().Single();
                return (board.CardFilesRepositoryPath, board.CardFilesDirectorySlug);
            }
        }

        public string Snapshot()
        {
            var pins = Pins;
            return JsonSerializer.Serialize(new
            {
                pins.Path, pins.Slug, Lookup.Generation, Lookup.Reinspection,
                Files.Working, Files.Index, Files.Head, Files.Sha
            });
        }

        public void NoEffects(string before)
        {
            Files.Effects.ShouldBeEmpty();
            Snapshot().ShouldBe(before);
        }

        public void Unavailable(CardFileSyncBoardResult result)
        {
            Files.Probes.ShouldBeEmpty();
            result.BoardId.ShouldBe(BoardId);
            result.DryRun.ShouldBeFalse();
            result.WriteSkipReason.ShouldBe("git_error");
            result.CommitSkipReason.ShouldBe("git_error");
            result.Error.ShouldBe("Card-file inspection failed; retry reconciliation.");
            result.CommitSha.ShouldBeNull();
            (result.Written, result.Deleted, result.Unchanged).ShouldBe((0, 0, 0));
            result.Warnings.ShouldContain("git_error");
            result.Policy.BoardId.ShouldBe(BoardId);
            result.Policy.Eligible.ShouldBeFalse();
            result.Policy.Reason.ShouldBe("status_unavailable");
            result.Policy.Warnings.ShouldContain("git_error");
            result.Policy.WorkingTreeRemovalPending.ShouldBeNull();
            result.Policy.GitRemovalPending.ShouldBeNull();
            result.Policy.RemovalPending.ShouldBeTrue();
            var json = JsonSerializer.Serialize(result);
            json.ShouldNotContain("C2143_DIAGNOSTIC");
            json.ShouldNotContain(JsonSerializer.Serialize(_tree.FullName).Trim('"'));
        }

        public void CheckWritten(CardFileSyncBoardResult result)
        {
            (result.Written, result.Deleted, result.Unchanged).ShouldBe((2, 1, 0));
            result.Error.ShouldBeNull();
            result.WriteSkipReason.ShouldBeNull();
            Files.Working.Keys.Order().ToArray().ShouldBe(new[] { CardPath, IndexPath });
            Encoding.UTF8.GetString(Files.Working[CardPath]).ReplaceLineEndings("\n")
                .ShouldContain("identifier: CARD-0001\ntitle: \"Demo\"");
            Encoding.UTF8.GetString(Files.Working[IndexPath]).ShouldContain("[CARD-0001](CARD-0001-demo.md)");
        }

        public void Dispose()
        {
            var end = Stopwatch.GetTimestamp();
            _tree.Delete(recursive: true);
            Console.WriteLine($"C2143 setupMs={Stopwatch.GetElapsedTime(_start, _ready).TotalMilliseconds:F2} " +
                $"bodyMs={Stopwatch.GetElapsedTime(_ready, end).TotalMilliseconds:F2} cleanupMs={Stopwatch.GetElapsedTime(end).TotalMilliseconds:F2} " +
                $"membership={Git.Membership.Count} identity={Git.Identity.Count} injected={Git.Injected} " +
                $"phases={string.Join(',', Files.Probes.Select(p => p.Phase))} effects={string.Join(';', Files.Effects)}");
        }
    }

    private enum Fault { None, Timeout, Miss, Io, Cancel }

    private sealed class GitProbe(World w) : GitWorkspaceService(NullLogger<GitWorkspaceService>.Instance)
    {
        public Fault Next { get; set; }
        public Fault Injected { get; private set; }
        public Action? OnCancel { get; set; }
        public bool NonRepository { get; set; }
        public List<string> Membership { get; } = [];
        public List<(string Path, bool ProjectFree)> Identity { get; } = [];
        public List<string> Unexpected { get; } = [];

        public void CheckIdentity(params string[] paths)
        {
            Identity.Select(i => i.Path).ToArray().ShouldBe(paths);
            Identity.Any(i => i.ProjectFree).ShouldBeFalse();
        }

        protected internal override async Task<(int Code, string Stdout, string Stderr)> RunAsync(
            string workingDirectory, CancellationToken ct, params string[] args)
        {
            var path = Path.GetFullPath(workingDirectory);
            var root = path == w.A || path == w.Child ? w.A : path == w.B || path == w.BChild ? w.B : null;
            if (args.Contains("--is-inside-work-tree"))
            {
                Membership.Add(path);
                return (0, NonRepository || root is null ? "false" : "true", "");
            }
            if (!args.Contains("--show-toplevel"))
            {
                Unexpected.Add(path);
                throw new InvalidOperationException("Unexpected Git question");
            }
            Identity.Add((path, await w.ProjectFreeAsync()));
            if (path == w.Child && Next != Fault.None)
            {
                Injected = Next;
                Next = Fault.None;
                switch (Injected)
                {
                    case Fault.Timeout: return (-1, "", "timeout");
                    case Fault.Miss: return (128, "", "C2143_DIAGNOSTIC");
                    case Fault.Io: throw new IOException($"C2143_DIAGNOSTIC {path}");
                    case Fault.Cancel:
                        OnCancel!();
                        ct.ThrowIfCancellationRequested();
                        break;
                }
            }
            return NonRepository || root is null ? (128, "", "not a repository") : (0, root, "");
        }
    }

    private sealed class Repository(World w) : ICardFileRepository
    {
        public Dictionary<string, byte[]> Working { get; } = new() { [Old] = "old\r\n"u8.ToArray() };
        public Dictionary<string, string> Index { get; } = [];
        public Dictionary<string, string> Head { get; } = [];
        public string? Sha { get; private set; } = "initial";
        public List<string> Effects { get; } = [];
        public List<string> Roots { get; } = [];
        public List<string> Directories { get; } = [];
        public List<(string Phase, bool ProjectFree, bool AFree, bool BFree)> Probes { get; } = [];
        public Action? OnRoot { get; set; }
        public Action? OnInspect { get; set; }
        public bool Unborn { get; set; }
        public bool Unsafe { get; set; }

        private async Task ProbeAsync(string phase) =>
            Probes.Add((phase, await w.ProjectFreeAsync(), await w.FreeAsync(w.A), await w.FreeAsync(w.B)));

        private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');

        public void ValidatePath(string root, string path)
        {
            Roots.Add(root);
            if (root != path) return;
            if (Unsafe) throw new ConflictException("unsafe", "unsafe_card_file_path");
            var action = OnRoot;
            OnRoot = null;
            action?.Invoke();
        }

        public async Task<CardFileRepositoryState> InspectAsync(string root, string directory, CancellationToken ct)
        {
            Roots.Add(root);
            Directories.Add(directory);
            await ProbeAsync("inspect");
            OnInspect?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (Unborn) throw new IOException("C2143_DIAGNOSTIC unborn HEAD");
            return new(Working.Keys.ToArray(), new Dictionary<string, string>(Index), new Dictionary<string, string>(Head));
        }

        public void RemoveTemporaryFiles(string root, string directory, Guid boardId)
        {
            Roots.Add(root);
            Directories.Add(directory);
            Effects.Add("temporary");
        }

        public void Delete(string root, string path)
        {
            Roots.Add(root);
            var key = Relative(root, path);
            Effects.Add($"delete {key}");
            Working.Remove(key);
        }

        public Task UnstageAsync(string root, string directory, IReadOnlyList<string> paths, CancellationToken ct)
        {
            Roots.Add(root);
            Directories.Add(directory);
            Effects.Add($"unstage {string.Join(',', paths)}");
            foreach (var path in paths) Index.Remove(path);
            return Task.CompletedTask;
        }

        public async Task<CardFileCommitResult> CommitAsync(string root, string directory,
            IReadOnlyDictionary<string, string?> expected, string subject, CancellationToken ct)
        {
            Roots.Add(root);
            Directories.Add(directory);
            var removal = expected.Values.All(v => v is null);
            var phase = removal ? "remove" : "publish";
            Effects.Add($"{phase} {string.Join(',', expected.Keys.Order())}");
            await ProbeAsync(phase);
            foreach (var (path, text) in expected)
            {
                if (text is null) { Index.Remove(path); Head.Remove(path); }
                else Index[path] = Head[path] = text.ReplaceLineEndings("\n");
            }
            Sha = removal ? Removal : Publication;
            return new(Sha, null, null);
        }

        public Task<string?> ReadAsync(string root, string path, CancellationToken ct)
        {
            Roots.Add(root);
            return Task.FromResult(Working.TryGetValue(Relative(root, path), out var bytes) ? Encoding.UTF8.GetString(bytes) : null);
        }

        public async Task WriteAsync(string root, string path, string content, Guid boardId, CancellationToken ct)
        {
            Roots.Add(root);
            var key = Relative(root, path);
            Effects.Add($"write {key}");
            await ProbeAsync("write");
            Working[key] = Encoding.UTF8.GetBytes(content);
        }

        public Task<bool> IsIgnoredAsync(string root, IReadOnlyList<string> paths, CancellationToken ct)
        {
            Roots.Add(root);
            return Task.FromResult(false);
        }

        public Task<bool> HasIgnoreProtectionAsync(string root, IReadOnlyList<string> enabledSlugs, CancellationToken ct)
        {
            Roots.Add(root);
            return Task.FromResult(true);
        }

        public Task InstallIgnoreAsync(string root, CancellationToken ct)
        {
            Effects.Add("install");
            return Task.CompletedTask;
        }

        public Task<string> HashAsync(string root, string relativePath, string content, CancellationToken ct) =>
            Task.FromResult(content.ReplaceLineEndings("\n"));

        public Task<IReadOnlyList<string>> GetManagedGitPathsAsync(string root, string directory, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Index.Keys.Union(Head.Keys).ToArray());
    }
}
