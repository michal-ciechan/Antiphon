using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

public sealed partial class CardTaskFileService
{
    private async Task<Guid> ReadProjectIdAsync(Guid boardId, CancellationToken ct) =>
        await _store.FindProjectIdAsync(boardId, ct) ?? throw new NotFoundException(nameof(Board), boardId);

    public async Task<IDisposable> EnterBoardAsync(Guid boardId, bool wait, CancellationToken ct) =>
        await EnterProjectAsync(await ReadProjectIdAsync(boardId, ct), wait, null, ct);

    public async Task<IDisposable> EnterCardAsync(Guid cardId, CancellationToken ct)
    {
        var boardId = await _store.FindBoardIdAsync(cardId, ct)
            ?? throw new NotFoundException(nameof(Card), cardId);
        return await EnterBoardAsync(boardId, true, ct);
    }

    public async Task<IDisposable> EnterProjectAsync(Guid projectId, bool wait, string? newPath, CancellationToken ct)
    {
        var leases = new List<IDisposable>();
        try
        {
            leases.Add(await _gate.EnterProjectAsync(projectId, wait, ct) ?? throw Busy());
            var currentPath = await _store.FindProjectPathAsync(projectId, ct);
            var roots = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var path in new[] { currentPath, newPath })
            {
                if (string.IsNullOrWhiteSpace(path)) continue;
                try
                {
                    _repository.ValidatePath(path, path);
                    var root = await _git.GetRepoToplevelAsync(path, ct);
                    if (root is not null) roots.Add(Path.GetFullPath(root));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception) { /* Project lease still orders disable/repair of an unavailable target. */ }
            }
            foreach (var root in roots)
                leases.Add(await _gate.EnterRepositoryAsync(root, wait, ct) ?? throw Busy());
            return new CombinedLease(leases);
        }
        catch { foreach (var lease in leases.AsEnumerable().Reverse()) lease.Dispose(); throw; }
    }

    private static ConflictException Busy() => new("Card file sync is already running for this repository.", "card_file_sync_running");

    public void ValidateProjectTarget(string? path)
    {
        if (!string.IsNullOrWhiteSpace(path)) _repository.ValidatePath(path, path);
    }

    // Caller owns the mutation lease. IO unavailability does not prevent an ordinary
    // content save, but a positively identified unsafe/overlapping owner must refuse it.
    public async Task ValidateMutationTargetAsync(Guid boardId, CancellationToken ct)
    {
        var board = await ReadBoardAsync(boardId, ct);
        await ValidateCandidateTargetAsync(board, ct);
    }

    public async Task ValidateCandidateTargetAsync(Board board, CancellationToken ct)
    {
        try { await InspectBoardAsync(board, false, ct); }
        catch (OperationCanceledException) { throw; }
        catch (HttpException) { throw; }
        catch (Exception) { }
    }

    // Caller holds the old and new repository leases. Compare prospective ownership
    // before clearing stored pins, including legacy owners in other projects.
    public async Task ValidateProjectTargetChangeAsync(Guid projectId, string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var root = Path.GetFullPath(path);
        _repository.ValidatePath(root, root);
        var boards = await LookupBoardsAsync(ct);
        foreach (var board in boards.Where(b => b.ProjectId == projectId))
        {
            var slug = await UniqueBoardSlugAsync(board, ct, ignorePins: true);
            var target = Path.GetFullPath(Path.Combine(root, "docs", "cards", slug));
            _repository.ValidatePath(root, target);
            foreach (var other in boards.Where(b => b.ProjectId != projectId))
            {
                var otherRoot = other.CardFilesRepositoryPath ?? other.Project.LocalRepositoryPath;
                if (string.IsNullOrWhiteSpace(otherRoot)) continue;
                var otherSlug = other.CardFilesDirectorySlug ?? await UniqueBoardSlugAsync(other, ct);
                if (string.Equals(target, Path.GetFullPath(Path.Combine(otherRoot, "docs", "cards", otherSlug)), StringComparison.OrdinalIgnoreCase))
                    throw new ConflictException("Card-file directories have conflicting owners.", "card_file_directory_conflict");
            }
        }
    }

    private sealed class CombinedLease(List<IDisposable> leases) : IDisposable
    {
        private List<IDisposable>? _leases = leases;
        public void Dispose()
        {
            var held = Interlocked.Exchange(ref _leases, null);
            if (held is not null) foreach (var lease in held.AsEnumerable().Reverse()) lease.Dispose();
        }
    }

    private async Task<Board> ReadBoardAsync(Guid id, CancellationToken ct) =>
        await _store.FindBoardAsync(id, ct)
        ?? throw new NotFoundException(nameof(Board), id);

    private CardFileStatusDto BaseStatus(Board board) => new()
    {
        BoardId = board.Id, Enabled = _syncSettings.Enabled, SyncCardFiles = board.SyncCardFiles,
        RepositoryVisibility = board.Project.RepositoryVisibility,
        VisibilitySource = board.Project.RepositoryVisibility == RepositoryVisibility.Unknown ? "Unknown" : "Configured",
        AutoCommit = _syncSettings.AutoCommit, IntervalSeconds = _syncSettings.IntervalSeconds,
        Warnings = board.Project.RepositoryVisibility switch
        {
            RepositoryVisibility.Public => ["public_repository"],
            RepositoryVisibility.Unknown => ["repository_visibility_unknown"], _ => []
        }
    };

    public async Task<CardFileStatusDto> GetStatusAsync(Guid boardId, CancellationToken ct)
    {
        using var lease = await EnterBoardAsync(boardId, true, ct);
        return await StatusUnderGateAsync(await ReadBoardAsync(boardId, ct), ct);
    }

    private Task<CardFileStatusDto> StatusUnderGateAsync(Board board, CancellationToken ct) =>
        StatusUnderGateAsync(board, null, ct);

    private async Task<CardFileStatusDto> StatusUnderGateAsync(Board board, BoardTarget? target, CancellationToken ct)
    {
        try { return (await InspectBoardAsync(board, false, target, ct)).Status; }
        catch (OperationCanceledException) { throw; }
        catch (CardFileInspectionException ex) { return ex.Status; }
        catch (ConflictException ex) when (ex.Code is "unsafe_card_file_path" or "card_file_directory_conflict")
        { return BaseStatus(board) with { Reason = ex.Code, Warnings = Codes(BaseStatus(board).Warnings, [ex.Code]) }; }
        catch (Exception)
        { return BaseStatus(board) with { Reason = "status_unavailable", Warnings = Codes(BaseStatus(board).Warnings, ["status_unavailable"]) }; }
    }

    public async Task<CardFileCardStatusDto> GetCardStatusAsync(Guid cardId, CancellationToken ct)
    {
        using var lease = await EnterCardAsync(cardId, ct);
        var card = await _store.FindCardAsync(cardId, ct)
            ?? throw new NotFoundException(nameof(Card), cardId);
        var board = await StatusUnderGateAsync(await ReadBoardAsync(card.BoardId, ct), ct);
        var reason = card.CardFileVisibility == CardFileVisibility.Private
            && board.Reason is null or "no_publishable_cards" or "card_files_ignore_missing" or "card_file_path_ignored" or "card_file_cleanup_required"
            ? "card_private" : board.Reason;
        return new CardFileCardStatusDto
        {
            BoardId = board.BoardId, Enabled = board.Enabled, SyncCardFiles = board.SyncCardFiles,
            RepositoryVisibility = board.RepositoryVisibility, VisibilitySource = board.VisibilitySource,
            RepositoryPath = board.RepositoryPath, Directory = board.Directory,
            Eligible = reason is null, Reason = reason, Warnings = board.Warnings, Ignored = board.Ignored,
            WorkingTreeRemovalPending = board.WorkingTreeRemovalPending, GitRemovalPending = board.GitRemovalPending,
            AutoCommit = board.AutoCommit, IntervalSeconds = board.IntervalSeconds,
            CardFileVisibility = card.CardFileVisibility,
            RelativeFile = reason is null ? $"{board.Directory}/{CardTaskFileRenderer.CardFileName(card.Identifier, card.Title)}" : null
        };
    }

    private sealed record BoardInspection(Board Board, CardFileStatusDto Status, string? Root, string? AbsoluteDirectory,
        string Slug, IReadOnlyList<CardFilePublicCard> Cards, int Total,
        Dictionary<string, string> Desired, CardFileRepositoryState? Repository, HashSet<string> Removals);

    // Only a worktree has a usable Root. Keep the configured spelling for binding the policy read.
    private sealed record BoardTarget(Guid ProjectId, string? Configured, string? Root);

    private static string? EffectivePath(Board board) => board.CardFilesRepositoryPath ?? board.Project.LocalRepositoryPath;

    private async Task<BoardTarget> ResolveTargetAsync(Guid projectId, string? configured, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(configured)) return new(projectId, configured, null);
        var root = Path.GetFullPath(configured);
        _repository.ValidatePath(root, root);
        var worktree = Directory.Exists(root) && await _git.IsRepositoryAsync(root, ct);
        return new(projectId, configured, worktree ? root : null);
    }

    private Task<BoardInspection> InspectBoardAsync(Board board, bool empty, CancellationToken ct) =>
        InspectBoardAsync(board, empty, null, ct);

    private async Task<BoardInspection> InspectBoardAsync(Board board, bool empty, BoardTarget? target, CancellationToken ct)
    {
        var status = BaseStatus(board);
        var warnings = new HashSet<string>(status.Warnings, StringComparer.Ordinal);
        var total = await _store.CountCardsAsync(board.Id, ct);
        var slug = board.CardFilesDirectorySlug ?? await UniqueBoardSlugAsync(board, ct);
        var desired = new Dictionary<string, string>(StringComparer.Ordinal);
        var removals = new HashSet<string>(StringComparer.Ordinal);
        var cards = new List<CardFilePublicCard>();
        target ??= await ResolveTargetAsync(board.ProjectId, EffectivePath(board), ct);
        if (string.IsNullOrWhiteSpace(target.Configured))
        {
            status = status with { Reason = _syncSettings.Enabled ? "no_repository_path" : "card_file_sync_disabled",
                WorkingTreeRemovalPending = false, GitRemovalPending = false };
            return new(board, status, null, null, slug, cards, total, desired, null, removals);
        }
        if (target.Root is not { } root)
        {
            warnings.UnionWith(["card_file_cleanup_status_unknown", "card_file_cleanup_required"]);
            status = status with { Reason = _syncSettings.Enabled ? "not_a_git_repository" : "card_file_sync_disabled", Warnings = Codes(warnings) };
            return new(board, status, null, null, slug, cards, total, desired, null, removals);
        }
        if (slug.Length == 0 || slug.Length > 60 || slug != CardTaskFileRenderer.BoardSlug(slug))
            throw new ConflictException("Card-file directory is unsafe.", "unsafe_card_file_path");
        var directory = $"docs/cards/{slug}";
        var absolute = Path.Combine(root, "docs", "cards", slug);
        _repository.ValidatePath(root, absolute);
        try
        {
        // Compare all project targets, including legacy unpinned owners, before pinning/mutating.
        var others = (await LookupBoardsAsync(ct)).Where(b => b.Id != board.Id).ToList();
        foreach (var other in others)
        {
            var otherRoot = other.CardFilesRepositoryPath ?? other.Project.LocalRepositoryPath;
            if (string.IsNullOrWhiteSpace(otherRoot)) continue;
            var otherSlug = other.CardFilesDirectorySlug ?? await UniqueBoardSlugAsync(other, ct);
            if (string.Equals(Path.GetFullPath(Path.Combine(otherRoot, "docs", "cards", otherSlug)), absolute, StringComparison.OrdinalIgnoreCase))
                throw new ConflictException("Card-file directories have conflicting owners.", "card_file_directory_conflict");
        }
        var reason = new CardFilePolicyService().GetReason(_syncSettings.Enabled, board.ArchivedAt is not null,
            board.Project.ArchivedAt is not null, board.SyncCardFiles, board.Project.RepositoryVisibility, CardFileVisibility.Inherit);
        if (reason is null && !empty)
            cards = await _store.ListPublicCardsAsync(board.Id, ct);
        if (reason is null && cards.Count == 0) reason = "no_publishable_cards";
        foreach (var card in cards)
            desired[$"{directory}/{CardTaskFileRenderer.CardFileName(card.Identifier, card.Title)}"] = CardTaskFileRenderer.RenderCard(card);
        var indexPath = $"{directory}/INDEX.md";
        if (cards.Count > 0)
            desired[indexPath] = CardTaskFileRenderer.RenderIndex(board.Name, cards,
                cards.ToDictionary(c => c.Id, c => CardTaskFileRenderer.CardFileName(c.Identifier, c.Title)));
        var state = await _repository.InspectAsync(root, absolute, ct);
        foreach (var path in state.WorkingPaths.Concat(state.Index.Keys).Concat(state.Head.Keys))
            if (!desired.ContainsKey(path)) removals.Add(path);
        // INDEX can retain revoked identities despite its filename remaining desired. Compare public hashes only.
        if (cards.Count > 0 && cards.Count < total)
        {
            var content = desired[indexPath];
            var oid = await _repository.HashAsync(root, indexPath, content, ct);
            var working = await _repository.ReadAsync(root, Path.Combine(root, indexPath), ct);
            if ((working is not null && Normalize(working) != content)
                || (state.Index.TryGetValue(indexPath, out var staged) && staged != oid)
                || (state.Head.TryGetValue(indexPath, out var committed) && committed != oid)) removals.Add(indexPath);
        }
        var workPending = state.WorkingPaths.Any(removals.Contains);
        var gitPending = state.Index.Keys.Concat(state.Head.Keys).Any(removals.Contains);
        var stagedOnly = state.Index.Keys.Any(p => removals.Contains(p) && !state.Head.ContainsKey(p));
        var slugs = new List<string>();
        foreach (var enabled in others.Append(board).Where(b => b.SyncCardFiles
            && !string.IsNullOrWhiteSpace(b.CardFilesRepositoryPath ?? b.Project.LocalRepositoryPath)
            && string.Equals(Path.GetFullPath(b.CardFilesRepositoryPath ?? b.Project.LocalRepositoryPath!), root, StringComparison.OrdinalIgnoreCase)))
            slugs.Add(enabled.CardFilesDirectorySlug ?? await UniqueBoardSlugAsync(enabled, ct));
        var protectedByIgnore = await _repository.HasIgnoreProtectionAsync(root, slugs, ct);
        if (!protectedByIgnore) { warnings.Add("card_files_ignore_missing"); reason ??= "card_files_ignore_missing"; }
        bool? ignored = desired.Count > 0 ? await _repository.IsIgnoredAsync(root, desired.Keys.ToArray(), ct) : null;
        if (ignored == true) { warnings.Add("card_file_path_ignored"); reason ??= "card_file_path_ignored"; }
        if (workPending || gitPending) warnings.Add("card_file_cleanup_required");
        if (stagedOnly) warnings.Add("card_file_staged_private_residue");
        if (!workPending && gitPending) warnings.Add("card_file_git_cleanup_pending");
        if (gitPending) reason ??= stagedOnly ? "card_file_staged_private_residue" : "card_file_cleanup_required";
        if (!_syncSettings.Enabled) warnings.Add("card_file_sync_disabled");
        status = status with { RepositoryPath = root, Directory = directory, Eligible = reason is null,
            Reason = reason, Warnings = Codes(warnings), Ignored = ignored,
            WorkingTreeRemovalPending = workPending, GitRemovalPending = gitPending };
        return new(board, status, root, absolute, slug, cards, total, desired, state, removals);
        }
        catch (OperationCanceledException) { throw; }
        catch (HttpException) { throw; }
        catch (Exception)
        {
            throw new CardFileInspectionException(status with {
                RepositoryPath = root, Directory = directory, Eligible = false, Reason = "status_unavailable",
                WorkingTreeRemovalPending = null, GitRemovalPending = null,
                Warnings = Codes(status.Warnings, ["status_unavailable", "card_file_cleanup_status_unknown"])
            });
        }
    }

    private sealed class CardFileInspectionException(CardFileStatusDto status) : Exception("Card-file inspection unavailable.")
    {
        public CardFileStatusDto Status { get; } = status;
    }

    private static string[] Codes(params IEnumerable<string>[] sets) => sets.SelectMany(s => s).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
    private static string Normalize(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    public async Task ValidateEnableAsync(Board board, CancellationToken ct)
    {
        var candidate = new Board { Id = board.Id, ProjectId = board.ProjectId, Project = board.Project, Name = board.Name,
            CreatedAt = board.CreatedAt, SyncCardFiles = true, CardFilesDirectorySlug = board.CardFilesDirectorySlug,
            CardFilesRepositoryPath = board.CardFilesRepositoryPath, ArchivedAt = board.ArchivedAt };
        var status = (await InspectBoardAsync(candidate, false, ct)).Status;
        if (status.RepositoryPath is null || board.Project.RepositoryVisibility == RepositoryVisibility.Unknown
            || status.Warnings.Contains("card_files_ignore_missing"))
        {
            var reason = status.RepositoryPath is null ? status.Reason : board.Project.RepositoryVisibility == RepositoryVisibility.Unknown
                ? "repository_visibility_unknown" : "card_files_ignore_missing";
            throw new ConflictException("Card-file publication prerequisites are not satisfied.", "card_file_policy_refused",
                new Dictionary<string, object?> { ["reason"] = reason, ["warnings"] = status.Warnings,
                    ["repositoryPath"] = status.RepositoryPath, ["directory"] = status.Directory });
        }
    }

    public async Task<CardFileStatusDto> UpdateSettingsAsync(Guid boardId, bool? value, bool? expected, IEventBus events, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (value is null) errors["syncCardFiles"] = ["syncCardFiles is required."];
        if (expected is null) errors["expectedSyncCardFiles"] = ["expectedSyncCardFiles is required."];
        if (errors.Count > 0) throw new ValidationException(errors);
        using var lease = await EnterBoardAsync(boardId, true, ct);
        var board = await _store.ReloadBoardForSettingsAsync(boardId, ct);
        if (board.SyncCardFiles != expected) throw new ConflictException("Card-file policy changed; refresh and retry.", "card_file_policy_changed");
        if (board.SyncCardFiles != value)
        {
            if (value == true) await ValidateEnableAsync(board, ct);
            board.SyncCardFiles = value!.Value;
            await _work.SaveAsync(ct);
            InvalidateBoardLookups();
            await events.PublishToAllAsync("BoardChanged", new { boardId, projectId = board.ProjectId }, ct);
        }
        return await StatusUnderGateAsync(board, ct);
    }

    public async Task EnsureDrainedAsync(Guid projectId, Guid? boardId, CancellationToken ct)
    {
        var boards = await _store.ListProjectBoardsAsync(projectId, boardId, ct);
        var targets = new List<object>();
        foreach (var board in boards)
        {
            CardFileStatusDto status;
            try { status = (await InspectBoardAsync(board, true, ct)).Status; }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { status = BaseStatus(board); }
            if (status.RemovalPending) targets.Add(new { boardId = board.Id, status.RepositoryPath, status.Directory });
        }
        if (targets.Count > 0) throw new ConflictException("Drain the previous card-file targets before changing ownership.",
            "card_file_cleanup_required", new Dictionary<string, object?> { ["targets"] = targets });
    }

    public async Task<string[]> ProjectWarningsAsync(Guid projectId, bool install, CancellationToken ct)
    {
        using var lease = await EnterProjectAsync(projectId, true, null, ct);
        var project = await _store.FindProjectAsync(projectId, ct)
            ?? throw new NotFoundException(nameof(Project), projectId);
        var boards = (await LookupBoardsAsync(ct)).Where(b => b.ProjectId == projectId).ToList();
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(project.LocalRepositoryPath)) return [];
        try
        {
            var root = Path.GetFullPath(project.LocalRepositoryPath);
            _repository.ValidatePath(root, root);
            if (!Directory.Exists(root)) return ["card_files_ignore_missing"];
            // CARD-2928 review F3a: a probe that timed out or failed is not "no repository"; saying so would replace a known
            // warning (a staged private file) with card_files_ignore_missing.
            switch (await _git.InspectRepositoryAsync(root, ct))
            {
                case RepositoryInspection.NotWorktree: return ["card_files_ignore_missing"];
                case RepositoryInspection.Unavailable: return [install ? "card_files_ignore_missing" : "status_unavailable"];
            }
            var enabledOwners = (await LookupBoardsAsync(ct)).Where(b => b.SyncCardFiles &&
                    !string.IsNullOrWhiteSpace(b.CardFilesRepositoryPath ?? b.Project.LocalRepositoryPath)
                    && string.Equals(Path.GetFullPath(b.CardFilesRepositoryPath ?? b.Project.LocalRepositoryPath!), root, StringComparison.OrdinalIgnoreCase)).ToList();
            if (install && enabledOwners.Count == 0)
                await _repository.InstallIgnoreAsync(root, ct);
            var slugs = new List<string>();
            foreach (var board in enabledOwners)
                slugs.Add(board.CardFilesDirectorySlug ?? await UniqueBoardSlugAsync(board, ct));
            if (!await _repository.HasIgnoreProtectionAsync(root, slugs, ct)) warnings.Add("card_files_ignore_missing");
            foreach (var board in boards)
            {
                var status = await StatusUnderGateAsync(board, ct);
                warnings.UnionWith(status.Warnings.Where(w => w is "card_files_ignore_missing" or "card_file_cleanup_required"
                    or "card_file_cleanup_status_unknown" or "card_file_staged_private_residue" or "status_unavailable"));
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { warnings.Add(install ? "card_files_ignore_missing" : "status_unavailable"); }
        return Codes(warnings);
    }
}
