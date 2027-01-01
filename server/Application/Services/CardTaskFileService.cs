using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-0004: load a board's cards, render them into <c>docs/cards/&lt;slug&gt;/</c>, reconcile
/// that directory (write / delete / leave), and path-scoped commit when
/// <see cref="CardFileSyncSettings.AutoCommit"/> is on. Production AutoCommit defaults false.
/// </summary>
public sealed partial class CardTaskFileService
{
    private readonly ICardTaskFileStore _store;
    private readonly IUnitOfWork _work;
    private readonly ISetBasedWriter _writer;
    private readonly CardFileBoardLookup _boardLookup;
    private readonly CardTaskFileSyncGate _gate;
    private readonly IGitWorkspace _git;
    private readonly ICardFileRepository _repository;
    private readonly CardFileSyncSettings _syncSettings;
    private readonly ILogger<CardTaskFileService> _logger;

    public CardTaskFileService(
        ICardTaskFileStore store,
        IUnitOfWork work,
        ISetBasedWriter writer,
        CardTaskFileSyncGate gate,
        IGitWorkspace git,
        ILogger<CardTaskFileService> logger,
        ICardFileRepository repository,
        IOptions<CardFileSyncSettings>? settings = null,
        CardFileBoardLookup? boardLookup = null)
    {
        _store = store;
        _work = work;
        _writer = writer;
        _boardLookup = boardLookup ?? new CardFileBoardLookup();
        _gate = gate;
        _git = git;
        _logger = logger;
        _syncSettings = settings?.Value ?? new CardFileSyncSettings();
        _repository = repository;
    }

    public async Task<IReadOnlyList<CardFileSyncBoardResult>> SyncAllAsync(
        bool dryRun = false, CancellationToken ct = default)
    {
        if (!_syncSettings.Enabled) return [];
        var lookup = await _boardLookup.GetAsync(_store, _work, ct);
        var ids = new List<Guid>();
        var skipped = new List<CardFileBoardEntry>();
        foreach (var board in lookup.Boards)
        {
            if (_boardLookup.NeedsInspection(board)) ids.Add(board.Id);
            else skipped.Add(board);
        }
        // The clean-set skip is the database work. Every sweep still probes the pinned
        // directory and one index listing per repository, and a hit rejoins full inspection.
        foreach (var id in await ProbeSkippedAsync(skipped, ct))
            if (!ids.Contains(id)) ids.Add(id);
        var results = new List<CardFileSyncBoardResult>();
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            try { results.Add(await SyncBoardAsync(id, dryRun, ct)); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var board = await _store.FindBoardAsync(id, ct);
                var code = ex is HttpException http ? http.Code ?? "card_file_sync_error" : "card_file_sync_error";
                var basis = board is null ? new CardFileStatusDto { BoardId = id, Enabled = _syncSettings.Enabled } : BaseStatus(board);
                var policy = basis with { Reason = code, Warnings = Codes(basis.Warnings, [code]) };
                results.Add(new(id, board?.Name ?? "Unavailable board", null, 0, 0, 0, null, code, code,
                    "Card-file sync failed; retry reconciliation.", dryRun) { Policy = policy, Warnings = policy.Warnings });
                if (!dryRun) _gate.NoteSkipReason(id, null, code);
            }
        }
        return results;
    }

    public async Task<CardFileSyncBoardResult> SyncBoardAsync(Guid boardId, bool dryRun = false, CancellationToken ct = default)
    {
        if (!_syncSettings.Enabled) throw new ConflictException("Card file sync is disabled.", "card_file_sync_disabled");
        if (dryRun)
        {
            using var preview = await EnterBoardAsync(boardId, false, ct);
            return await ReconcileAsync(boardId, true, null, ct);
        }

        var projectId = await ReadProjectIdAsync(boardId, ct);
        using var projectLease = await _gate.EnterProjectAsync(projectId, wait: false, ct) ?? throw Busy();
        // This read locates the lock only. A pinned child owns files relative to the child,
        // but shares the enclosing checkout's lock even when the project points elsewhere.
        var routing = await ReadBoardAsync(boardId, ct);
        BoardTarget target;
        IDisposable? repositoryLease = null;
        try
        {
            target = await ResolveTargetAsync(projectId, EffectivePath(routing), ct);
            if (target.Root is { } root)
            {
                var toplevel = await _git.GetRepoToplevelAsync(root, ct);
                if (string.IsNullOrWhiteSpace(toplevel)) return InspectionFailed(routing, false);
                repositoryLease = await _gate.EnterRepositoryAsync(toplevel, wait: false, ct) ?? throw Busy();
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpException) { throw; }
        catch (Exception) { return InspectionFailed(routing, false); }

        using (repositoryLease)
            return await ReconcileAsync(boardId, false, target, ct);
    }

    private CardFileSyncBoardResult InspectionFailed(Board board, bool dryRun, CardFileStatusDto? policy = null)
    {
        policy ??= BaseStatus(board) with { Reason = "status_unavailable", Warnings = ["git_error", "status_unavailable"] };
        return new(board.Id, board.Name, null, 0, 0, 0, null, "git_error", "git_error",
            "Card-file inspection failed; retry reconciliation.", dryRun) { Policy = policy, Warnings = policy.Warnings };
    }

    private async Task<CardFileSyncBoardResult> ReconcileAsync(Guid boardId, bool dryRun, BoardTarget? target, CancellationToken ct)
    {
        // Read current policy under the acquired leases. A routing change needs a fresh attempt.
        var lookupGeneration = _boardLookup.Generation;
        var reinspection = _boardLookup.Reinspection;
        var board = await ReadBoardAsync(boardId, ct);
        if (target is not null && (board.ProjectId != target.ProjectId || EffectivePath(board) != target.Configured))
            return InspectionFailed(board, dryRun);

        BoardInspection inspection;
        try { inspection = await InspectBoardAsync(board, false, target, ct); }
        catch (OperationCanceledException) { throw; }
        catch (HttpException) { throw; }
        catch (CardFileInspectionException ex) { return InspectionFailed(board, dryRun, ex.Status); }
        catch (Exception) { return InspectionFailed(board, dryRun); }
        var status = inspection.Status;
        var written = 0;
        var deleted = 0;
        var unchanged = 0;
        string? sha = null, error = null;
        var writeSkip = status.Reason;
        string? commitSkip = dryRun ? "dry_run" : !_syncSettings.AutoCommit ? "autocommit_disabled" : "nothing_to_commit";
        var operationWarnings = new List<string>();
        var phase = "card_file_io_error";
        if (inspection.Root is { } root && inspection.AbsoluteDirectory is { } directory && inspection.Repository is { } state)
        {
            // Database failures precede filesystem effects and remain ordinary request failures.
            if (!dryRun && (board.CardFilesDirectorySlug is null || board.CardFilesRepositoryPath is null))
            {
                await _writer.UpdateAsync<Board>(b => b.Id == board.Id,
                    [ColumnValue<Board>.Of(b => b.CardFilesDirectorySlug, inspection.Slug),
                     ColumnValue<Board>.Of(b => b.CardFilesRepositoryPath, root)], ct);
                lookupGeneration = _boardLookup.Invalidate();
                board.CardFilesDirectorySlug = inspection.Slug;
                board.CardFilesRepositoryPath = root;
            }
            try
            {
                if (!dryRun)
                {
                    _repository.RemoveTemporaryFiles(root, directory, board.Id);
                }
                // Privacy cleanup completes before any additions, including a refreshed INDEX.
                foreach (var path in inspection.Removals.Order(StringComparer.Ordinal))
                {
                    ct.ThrowIfCancellationRequested();
                    if (!state.WorkingPaths.Contains(path)) continue;
                    if (!dryRun) _repository.Delete(root, Path.Combine(root, path));
                    deleted++;
                }
                var gitRemovals = inspection.Removals.Where(p => state.Index.ContainsKey(p) || state.Head.ContainsKey(p)).ToArray();
                var stagedOnly = gitRemovals.Where(p => state.Index.ContainsKey(p) && !state.Head.ContainsKey(p)).ToArray();
                phase = "git_error";
                if (!dryRun && stagedOnly.Length > 0)
                    await _repository.UnstageAsync(root, directory, stagedOnly, ct);
                var headRemovals = gitRemovals.Where(state.Head.ContainsKey).ToArray();
                var drained = headRemovals.Length == 0;
                if (headRemovals.Length > 0 && _syncSettings.AutoCommit)
                {
                    if (dryRun) drained = true;
                    else
                    {
                        var cleanup = await _repository.CommitAsync(root, directory,
                            headRemovals.ToDictionary(p => p, _ => (string?)null),
                            "antiphon: remove unpublished card files", ct);
                        sha = cleanup.Sha;
                        commitSkip = cleanup.SkipReason;
                        error = cleanup.Error;
                        drained = cleanup.Sha is not null || cleanup.SkipReason == "nothing_to_commit";
                        if (!drained) operationWarnings.Add(cleanup.SkipReason ?? "git_error");
                    }
                }
                var permission = inspection.Cards.Count > 0 && status.Reason is null or "card_file_cleanup_required" or "card_file_staged_private_residue";
                if (!drained)
                    writeSkip = permission ? error is not null ? "git_error" : "card_file_cleanup_required" : writeSkip;
                else if (permission)
                {
                    writeSkip = null;
                    phase = "card_file_io_error";
                    foreach (var (relative, content) in inspection.Desired)
                    {
                        ct.ThrowIfCancellationRequested();
                        var path = Path.Combine(root, relative);
                        var old = dryRun && inspection.Removals.Contains(relative) ? null : await _repository.ReadAsync(root, path, ct);
                        if (old is not null && Normalize(old) == content) { unchanged++; continue; }
                        if (!dryRun) await _repository.WriteAsync(root, path, content, board.Id, ct);
                        written++;
                    }
                    phase = "git_error";
                    if (!dryRun && _syncSettings.AutoCommit)
                    {
                        var publication = await _repository.CommitAsync(root, directory,
                            inspection.Desired.ToDictionary(p => p.Key, p => (string?)p.Value),
                            $"antiphon: sync card files ({board.Name})", ct);
                        sha = publication.Sha ?? sha;
                        commitSkip = publication.SkipReason;
                        error = publication.Error;
                        if (publication.SkipReason is not null and not "nothing_to_commit") operationWarnings.Add(publication.SkipReason);
                    }
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (HttpException) { throw; }
            catch (CardFileGitGuardException ex)
            {
                commitSkip = ex.Code;
                operationWarnings.Add(ex.Code);
                if (writeSkip is null or "card_file_cleanup_required" or "card_file_staged_private_residue") writeSkip = ex.Code;
            }
            catch (Exception)
            {
                writeSkip = commitSkip = phase;
                error = phase == "git_error" ? "Card-file Git operation failed; retry reconciliation."
                    : "Card-file filesystem operation failed; retry reconciliation.";
                operationWarnings.Add(phase);
            }
            if (!dryRun) status = await StatusUnderGateAsync(board, target, ct);
        }
        if (!dryRun && !board.SyncCardFiles && !status.RemovalPending && error is null
            && operationWarnings.Count == 0 && !_work.InTransaction)
            _boardLookup.NoteCleanOptedOut(board.Id, lookupGeneration, reinspection);
        var warnings = Codes(status.Warnings, operationWarnings);
        if (!dryRun) _gate.NoteSkipReason(board.Id, inspection.Root, writeSkip ?? (error is not null ? commitSkip : null));
        return new(board.Id, board.Name, status.Directory, written, deleted, unchanged, sha, writeSkip, commitSkip, error, dryRun)
        {
            EligibleCards = inspection.Cards.Count, ExcludedCards = inspection.Total - inspection.Cards.Count,
            Policy = status, Warnings = warnings
        };
    }

    public void InvalidateBoardLookups() => _boardLookup.Invalidate();

    /// <summary>CARD-2928: after a card's file visibility changed on the board: invalidates the lookup and tells the project
    /// list's remembered warnings which board it was.</summary>
    public void InvalidateCardVisibility(Guid boardId)
    {
        _boardLookup.Invalidate();
        _boardLookup.NoteCardVisibilityChanged(boardId);
    }

    /// <summary>
    /// CARD-2928: what <see cref="ProjectWarningsAsync"/> depends on besides Git, from the shared ownership snapshot: the
    /// project's repository and visibility, and every board that is the project's or whose card-file repository is the project's.
    /// </summary>
    public async Task<ProjectCardFileInputs> ProjectWarningInputsAsync(Project project, CancellationToken ct)
    {
        var root = Normalized(project.LocalRepositoryPath);
        var boards = (await _boardLookup.GetAsync(_store, _work, ct)).Boards
            .Where(b => b.ProjectId == project.Id
                || (root is not null && string.Equals(Normalized(b.CardFilesRepositoryPath ?? b.LocalRepositoryPath), root, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(b => b.Id)
            .ToList();
        var key = string.Join("\n", boards.Select(b => b.ToString())
            .Prepend($"{project.LocalRepositoryPath}|{project.RepositoryVisibility}|{project.ArchivedAt:O}"));
        return new ProjectCardFileInputs(key, boards.Select(b => b.Id).ToHashSet());

        static string? Normalized(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return null;
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception) { return path; }
        }
    }

    /// <summary>Reinspect opted-out boards in one repository and remove restored card files.</summary>
    public async Task SweepRepositoryAsync(string repositoryPath, CancellationToken ct)
    {
        if (!_syncSettings.Enabled || string.IsNullOrWhiteSpace(repositoryPath)) return;
        _boardLookup.RequestOptedOutReinspection(repositoryPath);
        var lookup = await _boardLookup.GetAsync(_store, _work, ct);
        var unverified = new List<string>();
        foreach (var board in lookup.Boards)
        {
            ct.ThrowIfCancellationRequested();
            if (!BoardUsesRepository(board, repositoryPath) || !_boardLookup.NeedsInspection(board)) continue;
            var result = await SyncBoardAsync(board.Id, dryRun: false, ct);
            if (result.Policy.GitRemovalPending is not null) continue;

            var slug = board.CardFilesDirectorySlug ?? lookup.UniqueSlug(board.ToBoard());
            if (slug.Length == 0 || slug != CardTaskFileRenderer.BoardSlug(slug))
                throw new ConflictException("Card-file directory is unsafe.", "unsafe_card_file_path");
            unverified.Add($":(glob,icase)docs/cards/{slug}/*.md");
        }

        // A failed admission leaves staged exports intact. CommitAll also stages untracked
        // files, so require a clean selection for just the affected boards before either commit.
        if (unverified.Count > 0 && await _git.GetDirtyPathsAsync(repositoryPath, unverified, ct) is not { Count: 0 })
            throw new ConflictException("Retry card-file cleanup before committing.", "card_file_cleanup_required");
    }

    private async Task<IReadOnlyList<Guid>> ProbeSkippedAsync(
        IReadOnlyList<CardFileBoardEntry> skipped, CancellationToken ct)
    {
        if (skipped.Count == 0) return [];
        var dirty = new List<Guid>();
        var byRepo = new Dictionary<string, List<(Guid Id, string Relative)>>(StringComparer.OrdinalIgnoreCase);
        foreach (var board in skipped)
        {
            if (!TryPinnedDirectory(board, out var root, out var relative, out var absolute))
            {
                dirty.Add(board.Id);
                continue;
            }
            try
            {
                if (Directory.Exists(absolute)
                    && Directory.EnumerateFiles(absolute, "*.md", SearchOption.TopDirectoryOnly).Any())
                    dirty.Add(board.Id);
            }
            catch (Exception) { dirty.Add(board.Id); }
            if (!byRepo.TryGetValue(root, out var group))
                byRepo[root] = group = [];
            group.Add((board.Id, relative));
        }
        foreach (var (root, group) in byRepo)
        {
            ct.ThrowIfCancellationRequested();
            var indexed = await _git.ListIndexedPathsAsync(root, group.Select(item => item.Relative).Distinct(StringComparer.Ordinal).ToArray(), ct);
            if (!indexed.Succeeded)
            {
                foreach (var item in group)
                    if (!dirty.Contains(item.Id)) dirty.Add(item.Id);
                continue;
            }
            foreach (var item in group)
            {
                if (dirty.Contains(item.Id)) continue;
                var prefix = item.Relative.TrimEnd('/') + "/";
                if (indexed.Items.Any(path => path.Equals(item.Relative, StringComparison.OrdinalIgnoreCase)
                    || path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                    dirty.Add(item.Id);
            }
        }
        return dirty;
    }

    private static bool TryPinnedDirectory(CardFileBoardEntry board, out string root, out string relative, out string absolute)
    {
        root = "";
        relative = "";
        absolute = "";
        var configured = board.CardFilesRepositoryPath ?? board.LocalRepositoryPath;
        var slug = board.CardFilesDirectorySlug;
        if (string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(slug)) return false;
        if (slug.Length > 60 || slug != CardTaskFileRenderer.BoardSlug(slug)) return false;
        try { root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)); }
        catch (Exception) { return false; }
        relative = "docs/cards/" + slug;
        absolute = Path.Combine(root, "docs", "cards", slug);
        return true;
    }

    private static bool BoardUsesRepository(CardFileBoardEntry board, string repositoryPath)
    {
        var configured = board.CardFilesRepositoryPath ?? board.LocalRepositoryPath;
        if (string.IsNullOrWhiteSpace(configured) || string.IsNullOrWhiteSpace(repositoryPath)) return false;
        try
        {
            return string.Equals(
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(configured)),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(repositoryPath)),
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    private async Task<string> UniqueBoardSlugAsync(Board board, CancellationToken ct, bool ignorePins = false) =>
        (await _boardLookup.GetAsync(_store, _work, ct)).UniqueSlug(board, ignorePins);

    private async Task<List<Board>> LookupBoardsAsync(CancellationToken ct) =>
        (await _boardLookup.GetAsync(_store, _work, ct)).Boards.Select(b => b.ToBoard()).ToList();
}
