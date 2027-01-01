using Antiphon.GitApi;
using Antiphon.GitInProcess;
using Antiphon.SessionRunner.Contracts;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Git;

public sealed partial class WorktreeManager : IWorktreeManager
{
    private const string BranchPrefix = "feat/card-";
    internal const string DirectoryPrefix = "card-";
    private const string MetadataDirectoryName = ".antiphon";
    private const string WorktreeMetadataDirectoryName = "worktrees";
    private static readonly Regex CardIdPattern = new("^[A-Za-z0-9._-]+$", RegexOptions.Compiled);
    private static readonly TimeSpan GitTimeout = TimeSpan.FromSeconds(30);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly GuardedWorktreeRemoval? _guardedRemoval;
    private readonly IRepositoryMutationLease _creationLeases;
    private readonly ILandingGit _creationGit;
    private readonly GitSettings _settings;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<WorktreeManager> _logger;
    private readonly ICardFileBoardLookup? _cardFiles;
    internal Func<ProcessStartInfo, Func<ProcessStartInfo, Process?>, Process?> StartProcess { get; init; }
        = static (start, launch) => launch(start);
    // Worktree metadata can use a frozen clock. Git must still time out against wall time.
    internal TimeProvider GitDeadlineClock { get; init; } = TimeProvider.System;

    public WorktreeManager(
        IOptions<GitSettings> settings,
        TimeProvider timeProvider,
        ILogger<WorktreeManager> logger,
        GuardedWorktreeRemoval? guardedRemoval = null,
        IRepositoryMutationLease? leases = null, ILandingGit? landingGit = null,
        ICardFileBoardLookup? cardFiles = null)
    {
        _guardedRemoval = guardedRemoval;
        _creationGit = landingGit ?? new LandingGit(cardFiles);
        _creationLeases = leases ?? new RepositoryMutationLease(_creationGit);
        _settings = settings.Value;
        _timeProvider = timeProvider;
        _healthProbes = new(timeProvider);
        _logger = logger;
        _cardFiles = cardFiles;
    }

    public async Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, CancellationToken ct)
    {
        var repository = ResolveExistingDirectory(repoPath, nameof(repoPath));
        await EnsureGitRepositoryAsync(repository, ct);
        await using var lease = await _creationLeases.TryAcquireAsync(repository,
            new RepositoryLeaseOwnerTag(null, RepositoryLeasePurposes.WorktreeProvision), ct);
        if (lease is null) throw new ConflictException("repository_busy_or_child_recovery_required");
        return await CreateAsync(repository, cardId, baseRef, lease, null, ct);
    }

    public Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef,
        RepositoryLease lease, CancellationToken ct) => CreateAsync(repoPath, cardId, baseRef, lease, null, ct);

    public async Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef, string? branch, CancellationToken ct)
    {
        var repository = ResolveExistingDirectory(repoPath, nameof(repoPath));
        await using var lease = await _creationLeases.TryAcquireAsync(repository,
            new RepositoryLeaseOwnerTag(null, RepositoryLeasePurposes.WorktreeProvision), ct);
        if (lease is null) throw new ConflictException("repository_busy_or_child_recovery_required");
        return await CreateAsync(repository, cardId, baseRef, lease, branch, ct);
    }

    public async Task<WorktreeInfo> CreateAsync(string repoPath, string cardId, string baseRef,
        RepositoryLease lease, string? branch, CancellationToken ct)
    {
        if (!_creationLeases.Owns(lease, await _creationGit.CommonDirectoryAsync(repoPath, ct)))
            throw new ConflictException("repository_lease_required");
        var repoFullPath = ResolveExistingDirectory(repoPath, nameof(repoPath));
        await EnsureGitRepositoryAsync(repoFullPath, ct);
        ValidateBaseRef(baseRef);

        var validatedCardId = ValidateCardId(cardId);
        if (branch is not null && (!DelegateBranchName.TryParse(branch, out var requested)
            || branch != requested.Branch || validatedCardId != "task-" + requested.ShortId))
            throw new ValidationException(nameof(branch), "Explicit delegate branch must own the task identifier.");
        var explicitBranch = branch is not null;
        branch ??= BuildBranchName(validatedCardId);
        var worktreeRoot = ResolveWorktreeRoot(create: true);
        var worktreePath = Path.GetFullPath(Path.Combine(worktreeRoot, BuildDirectoryName(validatedCardId)));
        EnsurePathUnderRoot(worktreePath, worktreeRoot, nameof(worktreePath));
        if (!_creationLeases.AllowsWorktree(lease, worktreePath, branch))
            throw new ConflictException("verification_window_worktree_mismatch");
        using var creationLock = LockCreation(worktreeRoot, worktreePath);

        if (DescribeUnusablePath(worktreePath) is { } unusable)
            throw RefuseRecovery(unusable, Run("Make it readable if it is not. To move it away", MoveFolderAway(worktreePath)));
        if (explicitBranch && await DescribeBranchLockAsync(repoFullPath, branch, ct) is { } held)
            throw held;
        // CARD-0695. Only a delegate names its branch; a card spawn keeps the plain refusals.
        var recovered = await RecoverInterruptedCreationAsync(repoFullPath, worktreeRoot, worktreePath, branch, ct);
        if (!explicitBranch) recovered = null;
        if ((recovered ?? await TryHealStaleRegistrationAsync(repoFullPath, worktreePath, ct)) is { } healed)
            return ToInfo(healed) with { Reattached = true, InitialSha = healed.InitialSha };

        // git adds into an empty folder, which is all that an add stopped at its first step leaves.
        if (Directory.Exists(worktreePath) && !(explicitBranch && FolderEntries(worktreePath) is []))
            throw explicitBranch
                ? RefuseRecovery($"Worktree path already exists: {worktreePath}, and it is not a checkout this task can use",
                    Run("To move the folder away", MoveFolderAway(worktreePath)))
                : new ConflictException($"Worktree path already exists: {worktreePath}");

        var branchExistedBefore = await BranchExistsAsync(repoFullPath, branch, ct);
        if (branchExistedBefore && !explicitBranch)
            throw new ConflictException($"Worktree branch already exists: {branch}");
        var kept = branchExistedBefore
            ? await RequireReattachableAsync(repoFullPath, worktreeRoot, worktreePath, validatedCardId, branch, baseRef, ct)
            : null;
        branchExistedBefore = kept is not null;
        WorktreeMetadata intent;
        if (kept is not null)
        {
            intent = kept with
            {
                CreationComplete = false, GitDirectory = null, LastTouchedAt = _timeProvider.GetUtcNow(),
            };
        }
        else
        {
            await EnsureRefExistsAsync(repoFullPath, baseRef, ct);
            var initialSha = await Open(repoFullPath, throwOnError: true).ResolveCommitAsync(baseRef, ct)
                ?? throw new InvalidOperationException($"Base ref '{baseRef}' resolves to no commit in {repoFullPath}.");
            var created = _timeProvider.GetUtcNow();
            intent = new WorktreeMetadata(2, validatedCardId, repoFullPath, worktreePath, branch,
                baseRef, created, created, CreationId: Guid.NewGuid(), InitialSha: initialSha);
        }
        // Persist ownership before starting add. A failed add can only undo this invocation's
        // unreturned creation at this exact original commit, never a mature/reused checkout.
        await SaveMetadataAsync(intent, ct);

        // Re-attach the existing branch without replacing commits from the previous attempt.
        string[] add = branchExistedBefore
            ? ["worktree", "add", worktreePath, branch]
            : ["worktree", "add", "-b", branch, worktreePath, baseRef];
        var canRollback = !branchExistedBefore;
        try
        {
            await RunGitAsync(repoFullPath, add, ct, onUnconfirmedChild: () => canRollback = false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or TimeoutException)
        {
            if (canRollback) await RollbackCreationAsync(intent);
            throw;
        }

        var now = _timeProvider.GetUtcNow();
        var info = new WorktreeInfo(
            validatedCardId,
            repoFullPath,
            worktreePath,
            branch,
            intent.BaseRef,
            now,
            now)
        {
            Reattached = branchExistedBefore,
            InitialSha = intent.InitialSha,
        };

        var admin = CanonicalGitPath((await RunGitAsync(worktreePath, ["rev-parse", "--absolute-git-dir"], ct)).Stdout);
        var completed = intent with { CreationComplete = true, GitDirectory = admin };
        await SaveMetadataAsync(completed, ct);
        return branchExistedBefore ? info : info with
        {
            RollbackCreationAsync = () => _creationLeases.Owns(lease, lease.CommonDirectory)
                ? RollbackCreationAsync(completed) : Task.CompletedTask,
        };
    }

    /// <summary>One creation, or the removal of what one left (CARD-2829), at a time for each path.</summary>
    private static FileStream LockCreation(string worktreeRoot, string worktreePath)
    {
        var creationLocks = Path.Combine(worktreeRoot, MetadataDirectoryName, "creation-locks");
        Directory.CreateDirectory(creationLocks);
        var lockName = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(NormalizePathForComparison(worktreePath))));
        return new FileStream(Path.Combine(creationLocks, lockName + ".lock"),
            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    public async Task<WorktreeInfo> CreateVerificationAsync(string repoPath, string identifier, string sha,
        RepositoryLease lease, CancellationToken ct)
    {
        if (!_creationLeases.Owns(lease, await _creationGit.CommonDirectoryAsync(repoPath, ct)))
            throw new ConflictException("repository_lease_required");
        var root = ResolveWorktreeRoot(create: true);
        var path = Path.Combine(root, BuildDirectoryName(ValidateCardId(identifier)));
        var saved = await FindMetadataByPathAsync(root, path, ct);
        // Verification recovery never invokes legacy stale-registration healing or rollback.
        if (saved is not null)
        {
            if (saved is not { SchemaVersion: 2, CreationComplete: true, CreationId: not null }
                || saved.InitialSha != sha || saved.CardId != identifier || saved.Branch != BuildBranchName(identifier))
                throw new ConflictException("verification_creation_identity_mismatch");
            return ToInfo(saved);
        }
        return await CreateAsync(repoPath, identifier, sha, lease, ct);
    }

    public async Task<VerificationWorktreeCreation?> ReadVerificationCreationAsync(string path, CancellationToken ct)
    {
        var metadata = await FindMetadataByPathAsync(ResolveWorktreeRoot(create: false), path, ct);
        if (metadata is not { SchemaVersion: 2, CreationComplete: true, CreationId: Guid id,
            InitialSha: not null, GitDirectory: not null }) return null;
        return new(id, metadata.RepoPath, metadata.Path, metadata.GitDirectory, metadata.Branch, metadata.InitialSha);
    }

    public async Task<IReadOnlyList<WorktreeInfo>> ListAsync(string repoPath, CancellationToken ct)
    {
        var repoFullPath = ResolveExistingDirectory(repoPath, nameof(repoPath));
        await EnsureGitRepositoryAsync(repoFullPath, ct);

        var worktreeRoot = ResolveWorktreeRoot(create: true);
        var metadataByPath = await LoadMetadataByPathAsync(worktreeRoot, ct);
        IReadOnlyList<GitWorktree> entries;
        try { entries = await Open(repoFullPath, throwOnError: true).WorktreesAsync(ct); }
        catch (InvalidOperationException)
        {
            if (!await FinishCommondirAsync(repoFullPath, ct)) throw;
            entries = await Open(repoFullPath, throwOnError: true).WorktreesAsync(ct);
        }
        var worktrees = new List<WorktreeInfo>();

        foreach (var entry in entries)
        {
            var path = CanonicalGitPath(entry.Path);
            if (!IsPathUnderRoot(path, worktreeRoot))
                continue;

            var branch = NormalizeBranchName(entry.Branch ?? string.Empty);
            if (!IsAntiphonBranch(branch))
                continue;

            if (metadataByPath.TryGetValue(NormalizePathForComparison(path), out var metadata))
            {
                // CARD-0695: a record that names another branch does not describe this task's own checkout; git does.
                // The row's branch is later landed or retired, so it must be the one that is checked out.
                worktrees.Add(metadata.Branch != branch && DelegateBranchName.TryParse(branch, out var own)
                    && metadata.CardId == "task-" + own.ShortId
                        ? ToInfo(metadata) with { Branch = branch, BaseRef = string.Empty }
                        : ToInfo(metadata));
                continue;
            }

            var cardId = DelegateBranchName.TryParse(branch, out var parsed)
                && Path.GetFileName(path) == "card-task-" + parsed.ShortId
                ? "task-" + parsed.ShortId : branch[BranchPrefix.Length..];
            var createdAt = Directory.Exists(path)
                ? new DateTimeOffset(Directory.GetCreationTimeUtc(path), TimeSpan.Zero)
                : _timeProvider.GetUtcNow();
            var lastTouchedAt = Directory.Exists(path)
                ? new DateTimeOffset(Directory.GetLastWriteTimeUtc(path), TimeSpan.Zero)
                : createdAt;

            worktrees.Add(new WorktreeInfo(
                cardId,
                repoFullPath,
                path,
                branch,
                string.Empty,
                createdAt,
                lastTouchedAt));
        }

        return worktrees;
    }

    private async Task<IReadOnlyList<DelegateWorktreeScanEntry>> ScanDelegateWorktreesCoreAsync(
        string repoPath, Func<string, CancellationToken, Task<GitCommandResult?>> listWorktrees, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
            return [];

        var repoFullPath = Path.GetFullPath(repoPath);
        var list = await listWorktrees(repoFullPath, ct);
        if (list is null)
            return [];
        if (list.ExitCode != 0)
        {
            _logger.LogWarning(
                "Worktree health scan skipped {RepoPath}: git worktree list failed ({ExitCode}): {StdErr}",
                repoFullPath,
                list.ExitCode,
                list.Stderr.Trim());
            return [];
        }

        var result = new List<DelegateWorktreeScanEntry>();
        var registeredBranches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in ParseWorktreeList(list.Stdout))
        {
            var branch = NormalizeBranchName(entry.Branch);
            if (!TryParseDelegateTaskBranch(branch, out var shortId))
                continue;

            registeredBranches.Add(branch);
            var path = CanonicalGitPath(entry.Path);
            var directoryExists = Directory.Exists(path);
            var gitMarker = Path.Combine(path, ".git");
            result.Add(new DelegateWorktreeScanEntry(
                repoFullPath,
                path,
                branch,
                shortId,
                Registered: true,
                Locked: entry.Locked,
                LockReason: entry.LockReason,
                DirectoryExists: directoryExists,
                GitFileExists: File.Exists(gitMarker) || Directory.Exists(gitMarker)));
        }

        // CARD-2711 item 4: for-each-ref reads only refs/heads/feat/card-*, where git branch took 2 to 3 s and ~1.6 GB
        // on a 51,000-ref repository. git, not libgit2: libgit2 read all refs to answer it (0.7 to 1.3 s and 62 MB
        // allocated per call on a generated 51,000-ref repository), and its for-each-ref answer declines a glob anyway.
        var branches = await RunGitAsync(
            repoFullPath, ["for-each-ref", "--format=%(refname)", "refs/heads/feat/card-*"], ct, throwOnError: false,
            useInProcess: false);
        if (branches.ExitCode == 0)
        {
            foreach (var raw in branches.Stdout.Replace("\r\n", "\n", StringComparison.Ordinal)
                         .Replace('\r', '\n')
                         .Split('\n'))
            {
                var name = raw.Trim();
                name = name.StartsWith("refs/heads/", StringComparison.Ordinal) ? name["refs/heads/".Length..] : name;
                if (!TryParseDelegateTaskBranch(name, out var shortId))
                    continue;
                if (registeredBranches.Contains(name))
                    continue;

                result.Add(new DelegateWorktreeScanEntry(
                    repoFullPath,
                    Path: string.Empty,
                    Branch: name,
                    ShortId: shortId,
                    Registered: false,
                    Locked: false,
                    LockReason: null,
                    DirectoryExists: false,
                    GitFileExists: false));
            }
        }

        return result;
    }

    private async Task<GitCommandResult?> ListRegisteredWorktreesAsync(string repository, CancellationToken ct) =>
        await RunGitAsync(repository, ["worktree", "list", "--porcelain"], ct, throwOnError: false);

    public async Task<IReadOnlyList<string>> ListKnownDelegateRepoPathsAsync(CancellationToken ct)
    {
        var worktreeRoot = ResolveWorktreeRoot(create: false);
        if (!Directory.Exists(worktreeRoot))
            return [];

        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var repos = new HashSet<string>(comparer);
        foreach (var record in await LoadMetadataRecordsAsync(worktreeRoot, ct))
        {
            if (!string.IsNullOrWhiteSpace(record.Metadata.RepoPath)
                && Directory.Exists(record.Metadata.RepoPath))
            {
                repos.Add(Path.GetFullPath(record.Metadata.RepoPath));
            }
        }

        return repos.ToList();
    }

    public async Task<IReadOnlyList<WorktreeResidueScanEntry>> ScanResidueCandidatesAsync(
        IReadOnlyList<string> extraRepoPaths, CancellationToken ct)
    {
        var worktreeRoot = ResolveWorktreeRoot(create: false);
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var byPath = new Dictionary<string, WorktreeResidueScanEntry>(comparer);
        var dangling = new List<WorktreeResidueScanEntry>();

        var repos = new HashSet<string>(comparer);
        foreach (var known in await ListKnownDelegateRepoPathsAsync(ct))
            AddRepoIfPresent(repos, known);
        foreach (var extra in extraRepoPaths)
            AddRepoIfPresent(repos, extra);

        foreach (var repo in repos)
        {
            ct.ThrowIfCancellationRequested();
            IReadOnlyList<DelegateWorktreeScanEntry> scan;
            try
            {
                scan = await ScanDelegateWorktreesCoreAsync(repo, ListRegisteredWorktreesAsync, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Worktree residue scan skipped for {RepoPath}", repo);
                continue;
            }

            foreach (var entry in scan)
            {
                if (entry.Registered)
                {
                    if (!Directory.Exists(worktreeRoot) || !IsPathUnderRoot(entry.Path, worktreeRoot))
                        continue;
                    var path = CanonicalGitPath(entry.Path);
                    byPath[NormalizePathForComparison(path)] = new WorktreeResidueScanEntry(
                        path,
                        entry.Branch,
                        repo,
                        Registered: true,
                        DirectoryExists: entry.DirectoryExists);
                    continue;
                }

                var expected = Directory.Exists(worktreeRoot) && TryParseDelegateTaskBranch(entry.Branch, out var shortId)
                    ? Path.GetFullPath(Path.Combine(worktreeRoot, $"card-task-{shortId}"))
                    : string.Empty;
                if (expected.Length > 0 && byPath.ContainsKey(NormalizePathForComparison(expected)))
                    continue;
                dangling.Add(new WorktreeResidueScanEntry(
                    expected,
                    entry.Branch,
                    repo,
                    Registered: false,
                    DirectoryExists: expected.Length > 0 && Directory.Exists(expected)));
            }
        }

        if (Directory.Exists(worktreeRoot))
        {
            var metadataByPath = await LoadMetadataByPathAsync(worktreeRoot, ct);
            foreach (var dir in Directory.EnumerateDirectories(worktreeRoot))
            {
                ct.ThrowIfCancellationRequested();
                if (WorktreeSetAside.IsTaskSetAside(dir))
                {
                    try
                    {
                        if (WorktreeNoFollowDelete.TryStamp(dir) is { Kind: "dir" })
                            byPath[NormalizePathForComparison(dir)] = new WorktreeResidueScanEntry(
                                dir, "", null, Registered: false, DirectoryExists: true) { IsSetAside = true };
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        _logger.LogWarning(ex, "Cannot inspect set-aside directory {Path}", dir);
                    }
                    continue;
                }
                var name = Path.GetFileName(dir);
                if (string.IsNullOrEmpty(name)
                    || !name.StartsWith("card-task-", StringComparison.OrdinalIgnoreCase))
                    continue;

                var path = Path.GetFullPath(dir);
                var key = NormalizePathForComparison(path);
                if (byPath.ContainsKey(key))
                    continue;
                if (dangling.Any(d => d.Path.Length > 0 && PathsEqual(d.Path, path)))
                    continue;

                var branch = InferAntiphonBranchFromDirectory(path) ?? $"feat/{name}";
                string? repo = null;
                if (metadataByPath.TryGetValue(key, out var metadata)
                    && !string.IsNullOrWhiteSpace(metadata.RepoPath))
                {
                    repo = metadata.RepoPath;
                    branch = string.IsNullOrWhiteSpace(metadata.Branch) ? branch : metadata.Branch;
                }
                else
                {
                    repo = TryRepoFromGitFile(path);
                }

                byPath[key] = new WorktreeResidueScanEntry(
                    path,
                    branch,
                    repo,
                    Registered: false,
                    DirectoryExists: true);
            }
        }

        foreach (var entry in dangling)
        {
            if (entry.Path.Length > 0 && byPath.ContainsKey(NormalizePathForComparison(entry.Path)))
                continue;
            if (entry.Path.Length > 0)
                byPath[NormalizePathForComparison(entry.Path)] = entry;
            else
                byPath[$"branch:{entry.RepoPath}:{entry.Branch}"] = entry;
        }

        return byPath.Values.ToList();
    }

    public async Task<WorktreeResidueGitState> InspectResidueAsync(
        string? repoPath, string? worktreePath, string? branch, string targetRef, CancellationToken ct)
    {
        var branchExists = false;
        var isAncestor = false;
        var ahead = 0;
        var tracked = true;
        var untracked = true;

        var repo = !string.IsNullOrWhiteSpace(repoPath) && Directory.Exists(repoPath)
            ? Path.GetFullPath(repoPath)
            : null;
        var normalizedBranch = string.IsNullOrWhiteSpace(branch) ? null : NormalizeBranchName(branch);

        if (repo is not null && normalizedBranch is not null)
        {
            branchExists = await BranchExistsAsync(repo, normalizedBranch, ct);
            if (branchExists && !string.IsNullOrWhiteSpace(targetRef))
            {
                try { isAncestor = await Open(repo).IsAncestorAsync(normalizedBranch, targetRef, ct); }
                catch (GitCommandException) { isAncestor = false; }
                var count = await RunGitAsync(
                    repo,
                    ["rev-list", "--count", $"{targetRef}..{normalizedBranch}"],
                    ct,
                    throwOnError: false);
                if (count.ExitCode == 0)
                    _ = int.TryParse(count.Stdout.Trim(), out ahead);
            }
        }

        var tree = !string.IsNullOrWhiteSpace(worktreePath) && Directory.Exists(worktreePath)
            ? Path.GetFullPath(worktreePath)
            : null;
        if (tree is not null)
        {
            var status = await RunGitAsync(
                tree,
                ["status", "--porcelain", "-z", "--untracked-files=all", "--ignored"],
                ct,
                throwOnError: false);
            if (status.ExitCode == 0)
                (tracked, untracked) = ParsePorcelainDirtiness(status.Stdout);
        }

        return new WorktreeResidueGitState(branchExists, isAncestor, ahead, tracked, untracked);
    }

    internal static (bool Tracked, bool Untracked) ParsePorcelainDirtiness(string stdout)
    {
        var tracked = false;
        var untracked = false;
        var records = stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            if (record.Length < 3 || record[2] != ' ')
                return (true, true); // Malformed output must never establish a clean checkout.
            if (record.StartsWith("?? ", StringComparison.Ordinal)
                || record.StartsWith("!! ", StringComparison.Ordinal))
                untracked = true;
            else
                tracked = true;
            if (record[0] is 'R' or 'C' || record[1] is 'R' or 'C')
                i++;
        }

        return (tracked, untracked);
    }

    internal static bool TryParseDelegateTaskBranch(string? branch, out string shortId)
    {
        var accepted = DelegateBranchName.TryParse(branch, out var parsed);
        shortId = accepted ? parsed.ShortId : string.Empty;
        return accepted;
    }

    public async Task RemoveAsync(string repoPath, string worktreePath, CancellationToken ct)
    {
        var result = await TryRemoveAsync(repoPath, worktreePath, mergedInto: null, ct);
        if (!result.IsClean)
            throw new InvalidOperationException(result.Residue ?? "Worktree removal left residue.");
    }

    public Task<WorktreeRemoval> TryRemoveAsync(
        string repoPath, string worktreePath, string? mergedInto, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // An age, target name or legacy event is not authority to erase a working directory.
        return Task.FromResult(new WorktreeRemoval(false, false, false, "typed_removal_authority_required"));
    }

    public Task<WorktreeRemoval> TryRemoveAsync(WorktreeRemovalRequest request, CancellationToken ct)
    {
        if (!IsPathUnderRoot(request.Source.WorktreePath, ResolveWorktreeRoot(create: false)))
            return Task.FromResult(new WorktreeRemoval(false, false, false, "worktree_outside_managed_root"));
        if (request.Purpose == WorktreeRemovalPurpose.UnclaimedCreation)
            return RemoveUnclaimedCreationAsync(request, ct);
        return _guardedRemoval?.RemoveAsync(request with { ManagedRoot = ResolveWorktreeRoot(create: false) }, ct)
            ?? Task.FromResult(new WorktreeRemoval(false, false, false, "removal_evidence_reader_required"));
    }

    public async Task TouchAsync(string worktreePath, CancellationToken ct)
    {
        var worktreeRoot = ResolveWorktreeRoot(create: true);
        var worktreeFullPath = Path.GetFullPath(worktreePath);
        EnsurePathUnderRoot(worktreeFullPath, worktreeRoot, nameof(worktreePath));

        var metadata = await FindMetadataByPathAsync(worktreeRoot, worktreeFullPath, ct);
        if (metadata is null)
            throw new NotFoundException("Worktree", worktreeFullPath);

        await SaveMetadataAsync(metadata with { LastTouchedAt = _timeProvider.GetUtcNow() }, ct);
    }

    public async Task<int> PruneStaleAsync(CancellationToken ct)
    {
        var worktreeRoot = ResolveWorktreeRoot(create: true);
        var staleAfter = TimeSpan.FromDays(Math.Max(1, _settings.WorktreeStaleAfterDays));
        var cutoff = _timeProvider.GetUtcNow() - staleAfter;
        var records = await LoadMetadataRecordsAsync(worktreeRoot, ct);
        var pruned = 0;

        foreach (var record in records)
        {
            ct.ThrowIfCancellationRequested();

            var metadata = record.Metadata;
            if (metadata.ResidueSince is null && metadata.LastTouchedAt > cutoff)
                continue;

            var worktreePath = Path.GetFullPath(metadata.Path);
            if (!IsPathUnderRoot(worktreePath, worktreeRoot))
            {
                _logger.LogWarning("Skipping stale worktree metadata outside root: {Path}", metadata.Path);
                continue;
            }

            if (!IsAntiphonBranch(metadata.Branch))
            {
                _logger.LogWarning("Skipping stale worktree metadata for non-Antiphon branch: {Branch}", metadata.Branch);
                continue;
            }

            if (!Directory.Exists(metadata.RepoPath))
            {
                _logger.LogWarning("Skipping stale worktree metadata because repo path does not exist: {RepoPath}", metadata.RepoPath);
                continue;
            }

            try
            {
                var removal = await TryRemoveAsync(metadata.RepoPath, worktreePath, mergedInto: null, ct);
                if (removal.IsClean)
                    pruned++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Failed to prune stale worktree {Path}", metadata.Path);
            }
        }

        return pruned;
    }

    internal static string ValidateCardId(string cardId)
    {
        if (string.IsNullOrWhiteSpace(cardId))
            throw new ValidationException(nameof(cardId), "Card id must not be empty.");

        if (cardId != cardId.Trim())
            throw new ValidationException(nameof(cardId), "Card id must not contain leading or trailing whitespace.");

        if (cardId.Contains("..", StringComparison.Ordinal))
            throw new ValidationException(nameof(cardId), "Card id must not contain path traversal segments.");

        if (!CardIdPattern.IsMatch(cardId))
            throw new ValidationException(nameof(cardId), "Card id may only contain letters, numbers, dots, underscores, and hyphens.");

        return cardId;
    }

    internal static string BuildBranchName(string cardId) => $"{BranchPrefix}{ValidateCardId(cardId)}";

    internal static string BuildDirectoryName(string cardId) => $"{DirectoryPrefix}{ValidateCardId(cardId)}";

    internal static bool IsPathUnderRoot(string path, string root)
    {
        var fullPath = NormalizePathForComparison(path);
        var fullRoot = NormalizePathForComparison(root);
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!Path.EndsInDirectorySeparator(fullRoot))
            fullRoot += Path.DirectorySeparatorChar;

        return fullPath.StartsWith(fullRoot, comparison);
    }

    internal static IReadOnlyList<WorktreePorcelainEntry> ParseWorktreeList(string stdout)
    {
        var entries = new List<WorktreePorcelainEntry>();
        string? path = null;
        string? branch = null;
        var locked = false;
        string? lockReason = null;
        var prunable = false;
        string? prunableReason = null;

        foreach (var rawLine in stdout.Replace("\r\n", "\n", StringComparison.Ordinal)
                     .Replace('\r', '\n')
                     .Split('\n'))
        {
            var line = rawLine.TrimEnd();
            if (line.Length == 0)
            {
                AddEntry();
                continue;
            }

            if (line.StartsWith("worktree ", StringComparison.Ordinal))
                path = line["worktree ".Length..];
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
                branch = line["branch ".Length..];
            else if (line.Equals("locked", StringComparison.Ordinal)
                     || line.StartsWith("locked ", StringComparison.Ordinal))
            {
                locked = true;
                lockReason = line.Equals("locked", StringComparison.Ordinal)
                    ? string.Empty
                    : line["locked ".Length..];
            }
            else if (line.Equals("prunable", StringComparison.Ordinal)
                     || line.StartsWith("prunable ", StringComparison.Ordinal))
            {
                prunable = true;
                prunableReason = line.Equals("prunable", StringComparison.Ordinal)
                    ? string.Empty
                    : line["prunable ".Length..];
            }
        }

        AddEntry();
        return entries;

        void AddEntry()
        {
            if (!string.IsNullOrWhiteSpace(path))
            {
                entries.Add(new WorktreePorcelainEntry(
                    path,
                    branch ?? string.Empty,
                    locked,
                    lockReason,
                    prunable,
                    prunableReason));
            }

            path = null;
            branch = null;
            locked = false;
            lockReason = null;
            prunable = false;
            prunableReason = null;
        }
    }

    private string ResolveWorktreeRoot(bool create) => WorktreeRoots.Resolve(_settings, create);

    private static string ResolveExistingDirectory(string path, string fieldName)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ValidationException(fieldName, "Path must not be empty.");

        var fullPath = Path.GetFullPath(path);
        if (!Directory.Exists(fullPath))
            throw new NotFoundException("Directory", fullPath);

        return fullPath;
    }

    private static void ValidateBaseRef(string baseRef)
    {
        if (string.IsNullOrWhiteSpace(baseRef))
            throw new ValidationException(nameof(baseRef), "Base ref must not be empty.");

        if (baseRef != baseRef.Trim())
            throw new ValidationException(nameof(baseRef), "Base ref must not contain leading or trailing whitespace.");

        if (baseRef[0] == '-' || baseRef.Any(char.IsControl))
            throw new ValidationException(nameof(baseRef), "Base ref contains invalid characters.");
    }

    private static void EnsurePathUnderRoot(string path, string root, string fieldName)
    {
        if (!IsPathUnderRoot(path, root))
            throw new ValidationException(fieldName, "Resolved worktree path must stay under Git:WorktreeBasePath.");
    }

    private async Task EnsureGitRepositoryAsync(string repoPath, CancellationToken ct)
    {
        var result = await RunGitAsync(repoPath, ["rev-parse", "--is-inside-work-tree"], ct, throwOnError: false);
        if (result.ExitCode != 0 || !result.Stdout.Trim().Equals("true", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException(nameof(repoPath), "Path must be a git working tree.");
    }

    private async Task EnsureRefExistsAsync(string repoPath, string baseRef, CancellationToken ct)
    {
        try
        {
            if (await Open(repoPath).ResolveCommitAsync(baseRef, ct) is not null)
                return;
        }
        catch (GitCommandException)
        {
        }

        // CARD-0666. Local only: this runs inside the dispatch claim, under the repository lease,
        // so it never fetches. A caller start SHA only origin had was fetched at create
        // (StartRefAvailability). The message names the ref for a consumer that only reads it;
        // the dispatch failure text also reads Errors (CARD-0619).
        var error = $"Base ref '{baseRef}' failed validation: it does not resolve to a commit in {repoPath}. "
            + "Dispatch does not fetch; a missing full start SHA is fetched from origin when the task is created.";
        throw new ValidationException(nameof(baseRef), error, "worktree_base_ref_unresolved", error);
    }

    private async Task<bool> BranchExistsAsync(string repoPath, string branch, CancellationToken ct)
    {
        var result = await RunGitAsync(repoPath, ["show-ref", "--verify", "--quiet", $"refs/heads/{branch}"], ct, throwOnError: false);
        return result.ExitCode == 0;
    }

    private async Task<string?> TryGetCurrentBranchAsync(string worktreePath, CancellationToken ct)
    {
        var result = await RunGitAsync(worktreePath, ["branch", "--show-current"], ct, throwOnError: false);
        return result.ExitCode == 0 && !string.IsNullOrWhiteSpace(result.Stdout)
            ? result.Stdout.Trim()
            : null;
    }

    private async Task<Dictionary<string, WorktreeMetadata>> LoadMetadataByPathAsync(string worktreeRoot, CancellationToken ct)
    {
        var records = await LoadMetadataRecordsAsync(worktreeRoot, ct);
        var comparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var byPath = new Dictionary<string, WorktreeMetadata>(comparer);

        foreach (var record in records)
        {
            byPath[NormalizePathForComparison(record.Metadata.Path)] = record.Metadata;
        }

        return byPath;
    }

    private async Task<WorktreeMetadata?> FindMetadataByPathAsync(string worktreeRoot, string worktreePath, CancellationToken ct)
    {
        var byPath = await LoadMetadataByPathAsync(worktreeRoot, ct);
        return byPath.TryGetValue(NormalizePathForComparison(worktreePath), out var metadata)
            ? metadata
            : null;
    }

    private async Task<IReadOnlyList<WorktreeMetadataRecord>> LoadMetadataRecordsAsync(string worktreeRoot, CancellationToken ct)
    {
        var metadataDirectory = GetMetadataDirectory(worktreeRoot);
        if (!Directory.Exists(metadataDirectory))
            return [];

        var records = new List<WorktreeMetadataRecord>();
        foreach (var filePath in Directory.EnumerateFiles(metadataDirectory, "*.json", SearchOption.TopDirectoryOnly))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var json = await File.ReadAllTextAsync(filePath, ct);
                var metadata = JsonSerializer.Deserialize<WorktreeMetadata>(json, JsonOptions);
                if (metadata is not null)
                    records.Add(new WorktreeMetadataRecord(filePath, metadata));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Skipping malformed worktree metadata file {Path}", filePath);
            }
        }

        return records;
    }

    private async Task SaveMetadataAsync(WorktreeMetadata metadata, CancellationToken ct)
    {
        var worktreeRoot = ResolveWorktreeRoot(create: true);
        EnsurePathUnderRoot(metadata.Path, worktreeRoot, nameof(metadata.Path));

        var metadataDirectory = GetMetadataDirectory(worktreeRoot);
        Directory.CreateDirectory(metadataDirectory);
        var filePath = GetMetadataFilePath(metadataDirectory, metadata.Path);
        var json = JsonSerializer.Serialize(metadata, JsonOptions);
        var temporary = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(Encoding.UTF8.GetBytes(json), ct);
            stream.Flush(true);
        }
        File.Move(temporary, filePath, overwrite: true);
    }

    private async Task DeleteMetadataForPathAsync(string worktreeRoot, string worktreePath, CancellationToken ct)
    {
        var metadataDirectory = GetMetadataDirectory(worktreeRoot);
        if (!Directory.Exists(metadataDirectory))
            return;

        var expectedFile = GetMetadataFilePath(metadataDirectory, worktreePath);
        if (File.Exists(expectedFile))
        {
            await DeleteMetadataFileAsync(expectedFile, ct);
            return;
        }

        var records = await LoadMetadataRecordsAsync(worktreeRoot, ct);
        foreach (var record in records.Where(record =>
                     PathsEqual(record.Metadata.Path, worktreePath)))
        {
            await DeleteMetadataFileAsync(record.FilePath, ct);
        }
    }

    private static Task DeleteMetadataFileAsync(string filePath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (File.Exists(filePath))
            File.Delete(filePath);
        return Task.CompletedTask;
    }

    private static string GetMetadataDirectory(string worktreeRoot) =>
        Path.Combine(worktreeRoot, MetadataDirectoryName, WorktreeMetadataDirectoryName);

    private static string GetMetadataFilePath(string metadataDirectory, string worktreePath) =>
        Path.Combine(metadataDirectory, $"{HashPath(worktreePath)}.json");

    private static string HashPath(string path)
    {
        var normalized = NormalizePathForComparison(path);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return NormalizePathForComparison(left).Equals(NormalizePathForComparison(right), comparison);
    }

    private static string NormalizePathForComparison(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    // rev-parse prints forward slashes. GitDirectory is persisted and compared as an OS path.
    internal static string CanonicalGitPath(string gitOutput) => Path.GetFullPath(gitOutput.Trim());

    private static string NormalizeBranchName(string branch)
    {
        const string refsHeadsPrefix = "refs/heads/";
        return branch.StartsWith(refsHeadsPrefix, StringComparison.Ordinal)
            ? branch[refsHeadsPrefix.Length..]
            : branch;
    }

    private static bool IsAntiphonBranch(string? branch) =>
        !string.IsNullOrWhiteSpace(branch)
        && branch.StartsWith(BranchPrefix, StringComparison.Ordinal)
        && branch.Length > BranchPrefix.Length;

    /// <summary>
    /// git 2.50: <c>fatal: '&lt;path&gt;' is not a working tree</c> (exit 128) when the directory
    /// is still on disk but git's registration under <c>.git/worktrees/</c> is already gone
    /// (CARD-0229 / CARD-0220 S4). Distinct from a still-registered tree whose <c>.git</c> is
    /// missing (<c>validation failed … /.git does not exist</c>).
    /// </summary>
    internal static bool IsAlreadyUnregisteredWorktreeError(string stderr) =>
        stderr.Contains("is not a working tree", StringComparison.Ordinal);

    internal static bool IsLockedWorktreeError(string stderr) =>
        stderr.Contains("locked working tree", StringComparison.OrdinalIgnoreCase)
        || stderr.Contains("cannot remove a locked", StringComparison.OrdinalIgnoreCase);

    private static string? InferAntiphonBranchFromDirectory(string worktreePath)
    {
        var name = Path.GetFileName(NormalizePathForComparison(worktreePath));
        if (string.IsNullOrEmpty(name)
            || !name.StartsWith(DirectoryPrefix, StringComparison.Ordinal)
            || name.Length <= DirectoryPrefix.Length)
            return null;

        var branch = "feat/" + name;
        return IsAntiphonBranch(branch) ? branch : null;
    }

    private static void AddRepoIfPresent(HashSet<string> repos, string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
            return;
        repos.Add(Path.GetFullPath(path));
    }

    /// <summary>
    /// A leftover worktree's <c>.git</c> file is <c>gitdir: &lt;repo&gt;/.git/worktrees/&lt;name&gt;</c>.
    /// </summary>
    internal static string? TryRepoFromGitFile(string worktreePath)
    {
        var gitFile = Path.Combine(worktreePath, ".git");
        if (!File.Exists(gitFile))
            return null;

        try
        {
            var text = File.ReadAllText(gitFile).Trim();
            const string prefix = "gitdir:";
            if (!text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return null;
            var gitdir = text[prefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(gitdir))
                return null;
            if (!Path.IsPathRooted(gitdir))
                gitdir = Path.GetFullPath(Path.Combine(worktreePath, gitdir));
            var worktreesDir = Path.GetDirectoryName(gitdir);
            if (worktreesDir is null
                || !string.Equals(Path.GetFileName(worktreesDir), "worktrees", StringComparison.OrdinalIgnoreCase))
                return null;
            var gitDir = Path.GetDirectoryName(worktreesDir);
            var repo = gitDir is null ? null : Path.GetDirectoryName(gitDir);
            return repo is not null && Directory.Exists(repo) ? Path.GetFullPath(repo) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string DirectoryResidueReason(string? gitRemoveError, string? directoryDeleteError)
    {
        if (!string.IsNullOrWhiteSpace(directoryDeleteError))
            return directoryDeleteError;
        if (!string.IsNullOrWhiteSpace(gitRemoveError))
            return gitRemoveError.StartsWith("git:", StringComparison.Ordinal)
                ? gitRemoveError
                : $"git: {gitRemoveError}";
        return "could not delete";
    }

    private static string? ComposeResidue(
        bool unregistered,
        bool directoryGone,
        bool branchDeleted,
        string path,
        string? directoryReason,
        string? branchResidue)
    {
        var parts = new List<string>();
        if (!directoryGone)
            parts.Add($"directory {path} still exists ({directoryReason ?? "could not delete"})");
        else if (!unregistered)
            parts.Add($"worktree registration for {path} remains");

        if (!branchDeleted)
            parts.Add(branchResidue ?? "branch kept");
        else if (parts.Count > 0)
            parts.Add("branch deleted");

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
            return string.Empty;
        var newline = trimmed.IndexOfAny(['\r', '\n']);
        return newline < 0 ? trimmed : trimmed[..newline];
    }

    private static WorktreeMetadata ToMetadata(WorktreeInfo info) => new(
        SchemaVersion: 1,
        CardId: info.CardId,
        RepoPath: info.RepoPath,
        Path: info.Path,
        Branch: info.Branch,
        BaseRef: info.BaseRef,
        CreatedAt: info.CreatedAt,
        LastTouchedAt: info.LastTouchedAt,
        ResidueSince: null);

    private static WorktreeInfo ToInfo(WorktreeMetadata metadata) => new(
        metadata.CardId,
        metadata.RepoPath,
        metadata.Path,
        metadata.Branch,
        metadata.BaseRef,
        metadata.CreatedAt,
        metadata.LastTouchedAt)
    {
        CreationIncomplete = metadata is { SchemaVersion: >= 2, CreationComplete: false },
    };

    private TimeSpan TimeoutFor(IReadOnlyList<string> arguments)
    {
        // Both write a whole checkout.
        if (arguments is ["worktree", "add", ..] or ["checkout-index", ..])
        {
            var seconds = _settings.WorktreeAddTimeoutSeconds > 0
                ? _settings.WorktreeAddTimeoutSeconds
                : 180;
            return TimeSpan.FromSeconds(seconds);
        }

        if (arguments.Count >= 2
            && arguments[0].Equals("worktree", StringComparison.Ordinal)
            && arguments[1].Equals("remove", StringComparison.Ordinal))
        {
            var seconds = _settings.WorktreeRemoveTimeoutSeconds > 0
                ? _settings.WorktreeRemoveTimeoutSeconds
                : 300;
            return TimeSpan.FromSeconds(seconds);
        }

        return GitTimeout;
    }

    /// <summary>
    /// A registered worktree whose directory is gone is a dead end for every future dispatch of
    /// that task id (CARD-0220). Heal it before the path/branch conflict checks so create can
    /// proceed, by giving the registration its directory back. Nothing is removed. Null when there is
    /// nothing to heal, otherwise the healed creation record.
    /// </summary>
    private async Task<WorktreeMetadata?> TryHealStaleRegistrationAsync(
        string repoPath, string worktreePath, CancellationToken ct)
    {
        IReadOnlyList<GitWorktree> list;
        try { list = await Open(repoPath).WorktreesAsync(ct); }
        catch (GitCommandException) { throw new ConflictException("Worktree registration inspection failed; nothing removed."); }
        var stale = list.FirstOrDefault(entry => PathsEqual(entry.Path, worktreePath));
        if (stale is null || Directory.Exists(worktreePath))
            return null;

        var root = ResolveWorktreeRoot(false);
        var metadata = await FindMetadataByPathAsync(root, worktreePath, ct);
        var branch = metadata?.Branch ?? NormalizeBranchName(stale.Branch ?? "<its branch>");
        var known = await TryFindAdminAsync(repoPath, worktreePath, ct);
        async Task<ConflictException> RefuseAsync(string reason, string wayOut = "") => RefuseRecovery(
            $"The folder of registered worktree {worktreePath} is missing and {reason}",
            wayOut + await SetRegistrationAsideAsync(repoPath, worktreePath, branch, ct));

        // CARD-0695: an incomplete record is healed too. The add died before its final save, so only the admin
        // directory's name is missing from it, and git's own registration gives that.
        if (metadata is not { SchemaVersion: 2, CreationId: not null, InitialSha: not null }
            || metadata is { CreationComplete: true, GitDirectory: null })
            throw await RefuseAsync($"no creation record under {root} proves which task made it");
        if (!PathsEqual(metadata.RepoPath, repoPath))
            throw await RefuseAsync($"the creation record names repository {metadata.RepoPath}");
        if (stale.IsLocked)
            throw await RefuseAsync("its registration is locked" + (known is null ? "" : $" ({ReadLockReason(known)})"));
        var refName = "refs/heads/" + metadata.Branch;
        if (stale.Branch != refName)
            throw await RefuseAsync($"its HEAD is {(stale.Branch ?? "detached at " + stale.Head)}, not on {refName}");

        var admin = metadata.GitDirectory ?? known;
        try
        {
            var common = CanonicalGitPath(await Open(repoPath).CommonDirectoryAsync(ct));
            if (admin is null || !Directory.Exists(admin) || !IsPathUnderRoot(admin, Path.Combine(common, "worktrees"))
                || !AdminNames(admin, worktreePath)
                || (await File.ReadAllTextAsync(Path.Combine(admin, "HEAD"), ct)).Trim() != "ref: " + refName)
                throw await RefuseAsync($"the recorded registration {admin ?? "(none)"} is not the one git lists there");
            // checkout-index of a missing index writes no file and succeeds: every file would then read as deleted.
            if (!File.Exists(Path.Combine(admin, "index")))
                throw await RefuseAsync($"its registration {admin} has no index to restore it from");
            if (await Open(repoPath).ResolveCommitAsync(refName, ct) is not { } tip)
                throw await RefuseAsync($"{refName} does not resolve to a commit",
                    (await File.ReadAllLinesAsync(Path.Combine(admin, "logs", "HEAD"), ct)).LastOrDefault()?.Split(' ') is [_, var last, ..]
                        ? Run("To put the branch back at the last commit its log names", $"git -C \"{repoPath}\" update-ref {refName} {last}") + "\n"
                        : "");
            if (!metadata.CreationComplete && !await Open(repoPath).IsAncestorAsync(metadata.InitialSha, tip, ct))
                throw await RefuseAsync($"the tip {tip} of {metadata.Branch} does not descend from {metadata.InitialSha}, where the task started it");
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            throw await RefuseAsync($"its registration could not be read ({FirstLine(ex.Message)})");
        }

        // Reconstruct from the retained index, not reset --hard: staged resolutions and branch commits survive.
        try { await RebuildDirectoryAsync(repoPath, root, worktreePath, admin, ct); }
        catch (Exception ex) when (ex is InvalidOperationException || IsUnreadable(ex))
        {
            throw await RefuseAsync($"it could not be restored from its registration ({FirstLine(ex.Message)})",
                "Often another program holds the folder for a moment: retry the task first. Only if it is refused again:\n");
        }
        if (!metadata.CreationComplete)
        {
            metadata = metadata with { CreationComplete = true, GitDirectory = admin };
            await SaveMetadataAsync(metadata, ct);
        }
        return metadata;
    }

    private static string ReadLockReason(string admin)
    {
        try { return File.ReadAllText(Path.Combine(admin, "locked")).Trim() is { Length: > 0 } reason ? reason : "no reason given"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "reason unreadable"; }
    }

    /// <summary>
    /// CARD-1448: a killed <c>git worktree add</c> (timeout, tick cancellation, a restart) leaves the
    /// registration <c>locked initializing</c> over a partial checkout, and its intent never reaches
    /// CreationComplete. Remove it so the caller adds afresh, but only when the saved schema-2 intent
    /// is incomplete, exactly one registration at the path is locked <c>initializing</c> on the
    /// intent's branch, and that branch is still at InitialSha. Any mismatch removes nothing.
    /// </summary>
    /// <remarks>
    /// CARD-0695: returns the record when the creation turned out complete but for its final save. A registration
    /// without HEAD and index is an add stopped before it wrote them; its folder then holds at most <c>.git</c>.
    /// </remarks>
    private async Task<WorktreeMetadata?> RecoverInterruptedCreationAsync(
        string repoPath, string worktreeRoot, string worktreePath, string branch, CancellationToken ct)
    {
        var intent = await FindMetadataByPathAsync(worktreeRoot, worktreePath, ct);
        if (intent is not { SchemaVersion: >= 2, CreationComplete: false })
            return null;
        var list = await RunGitAsync(repoPath, ["worktree", "list", "--porcelain"], ct, throwOnError: false);
        if (list.ExitCode != 0)
            throw new ConflictException("Worktree registration inspection failed; nothing removed.");
        var matching = ParseWorktreeList(list.Stdout).Where(entry => PathsEqual(entry.Path, worktreePath)).ToArray();
        if (matching.Length == 0)
            return null; // The add never registered: the ordinary path/branch checks decide.
        var refName = "refs/heads/" + branch;
        string? tip;
        try { tip = await Open(repoPath).ResolveCommitAsync(refName, ct); }
        catch (Exception ex) when (IsUnreadable(ex)) { tip = null; }
        if (intent is { SchemaVersion: 2, CreationId: not null, InitialSha: not null }
            && PathsEqual(intent.RepoPath, repoPath) && intent.Branch == branch
            && matching.Length == 1 && !matching[0].Locked && matching[0].Branch == refName && tip is not null
            && await TryHealCompletedCreationAsync(repoPath, worktreePath, intent, ct) is { } completed)
            return completed;
        // CARD-0695: unlocked and without a directory is not an interrupted checkout; the heal restores or refuses it.
        if (matching.Length == 1 && !matching[0].Locked && !Directory.Exists(worktreePath))
            return null;
        // A restart while attaching a kept branch: that branch was at AttachedSha, commits of its own included.
        var start = intent.AttachedSha ?? intent.InitialSha;
        var admin = await TryFindAdminAsync(repoPath, worktreePath, ct);
        async Task<ConflictException> RefuseAsync(string reason, string? wayOut = null) => RefuseRecovery(
            $"Incomplete worktree creation at {worktreePath} is not recovered: {reason}",
            wayOut ?? await SetRegistrationAsideAsync(repoPath, worktreePath, branch, ct));
        if (intent is not { SchemaVersion: 2, CreationId: not null, InitialSha: not null } || start is null)
            throw await RefuseAsync("its creation record lacks the starting commit");
        if (!PathsEqual(intent.RepoPath, repoPath) || intent.Branch != branch)
            throw await RefuseAsync($"its creation record names branch {intent.Branch} in {intent.RepoPath}, not {branch} in {repoPath}");
        if (matching.Length != 1)
            throw await RefuseAsync($"the path is registered {matching.Length} times");
        if (!matching[0].Locked)
            throw await RefuseAsync("its registration is unlocked but the folder is not a complete checkout of the branch");
        if (matching[0].LockReason != "initializing")
            throw await RefuseAsync($"its registration is locked ({(string.IsNullOrEmpty(matching[0].LockReason) ? "no reason given" : matching[0].LockReason)})");
        var entries = FolderEntries(worktreePath);
        var beforeHead = admin is not null && !Path.Exists(Path.Combine(admin, "HEAD")) && !Path.Exists(Path.Combine(admin, "index"));
        if (matching[0].Branch != refName && !(beforeHead && entries is [] or [".git"]))
            throw await RefuseAsync($"its HEAD is not on {refName}");
        if (tip is null)
            throw await RefuseAsync($"{refName} does not resolve to a commit");
        if (tip != start)
            throw await RefuseAsync($"{branch} is at {tip}, not at its starting commit {start}");
        // CARD-1502 (D): the recovery deletes the branch; update-ref does not check other worktrees.
        if (ParseWorktreeList(list.Stdout).FirstOrDefault(entry => !PathsEqual(entry.Path, worktreePath) && entry.Branch == refName) is { } holder)
            throw await RefuseAsync($"{branch} is checked out in another worktree, {holder.Path}", FreeBranch(holder.Path));
        // The registration is deleted below with everything it holds.
        if (admin is null)
            throw await RefuseAsync("it has no unique registration");
        if (DescribeForeignFolder(worktreePath, admin) is { } foreign)
            throw await RefuseAsync(foreign, Run("To move the folder away", MoveFolderAway(worktreePath)));
        if (await DescribeAdminWorkAsync(repoPath, admin, start, ct) is { } work)
            throw await RefuseAsync(work);

        // update-ref -d needs the packed-refs lock even for a loose branch. A dead Git
        // journal gives no ownership of that lock. Preserve the registration as well.
        var common = CanonicalGitPath(await Open(repoPath, throwOnError: true).CommonDirectoryAsync(ct));
        var packedLock = Path.Combine(common, "packed-refs.lock");
        if (File.Exists(packedLock))
        {
            var move = packedLock.IndexOfAny(['\'', '\r', '\n', '[', ']', '*', '?']) < 0
                ? $"\nmv '{packedLock}' '{packedLock}.kept-{Guid.NewGuid():N}'\n"
                : " ";
            throw new ConflictException($"Interrupted worktree creation kept because packed-refs.lock exists in {common}. "
                + "Wait for other writers. Only after confirming no Git process uses the repository, move the stale lock aside,"
                + move + "then retry the task.");
        }

        _logger.LogWarning(
            "Recovering interrupted worktree creation {CreationId} at {Path}: removing the locked initializing registration and adding {Branch} again",
            intent.CreationId, worktreePath, branch);
        // Not `git worktree remove`: stopped part-way it leaves files without a .git, which it then refuses itself. And
        // not a prune, which would also drop other missing registrations.
        try { DeleteInterruptedCreation(worktreeRoot, worktreePath, admin); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ConflictException(
                $"Interrupted worktree creation at {worktreePath} could not be removed completely ({FirstLine(ex.Message)}). "
                + "It holds no work, and a retry continues the removal. Close any program that uses the folder, " + Retry);
        }

        IReadOnlyList<GitWorktree>? remaining;
        try { remaining = await Open(repoPath).WorktreesAsync(ct); }
        catch (GitCommandException) { remaining = null; }
        if (remaining is null || remaining.Any(entry => PathsEqual(entry.Path, worktreePath)))
            throw new ConflictException($"Interrupted worktree creation at {worktreePath} is still registered after removal.");
        // CARD-0695: a branch that was being attached again is not this add's to delete. Its record stays, and the
        // caller attaches it once more.
        if (intent.AttachedSha is not null)
            return null;
        var delete = await RunGitAsync(repoPath, ["update-ref", "--no-deref", "-d", refName, intent.InitialSha], ct, throwOnError: false);
        if (delete.ExitCode != 0)
            throw new ConflictException($"Interrupted worktree creation branch {branch} could not be deleted and is kept ({FirstLine(delete.Stderr)}): {Retry}");
        await DeleteMetadataForPathAsync(worktreeRoot, worktreePath, ct);
        return null;
    }

    /// <summary>
    /// CARD-1502: the process died between <c>git worktree add</c> returning and the final save, so a
    /// complete checkout still carries an incomplete intent. Mark it complete (removing nothing) only
    /// when its registration is unlocked on the intent's branch, it is this repository's linked
    /// worktree, HEAD is that branch and resolves, the index exists and the branch tip is at or
    /// ahead of InitialSha. Otherwise null, and the caller refuses as before.
    /// </summary>
    private async Task<WorktreeMetadata?> TryHealCompletedCreationAsync(
        string repoPath, string worktreePath, WorktreeMetadata intent, CancellationToken ct)
    {
        var refName = "refs/heads/" + intent.Branch;
        if (!File.Exists(Path.Combine(worktreePath, ".git")))
            return null;
        var admin = await RunGitAsync(worktreePath, ["rev-parse", "--absolute-git-dir"], ct, throwOnError: false);
        string common;
        GitCommandResult head;
        bool resolves, ahead;
        try
        {
            common = await Open(repoPath).CommonDirectoryAsync(ct);
            head = await RunGitAsync(worktreePath, ["symbolic-ref", "-q", "HEAD"], ct, throwOnError: false);
            resolves = await Open(worktreePath).ResolveCommitAsync("HEAD", ct) is not null;
            ahead = await Open(repoPath).IsAncestorAsync(intent.InitialSha!, refName, ct);
        }
        catch (Exception ex) when (IsUnreadable(ex))
        {
            return null;
        }
        if (admin.ExitCode != 0 || head.ExitCode != 0 || !resolves || !ahead)
            return null;
        var adminDir = CanonicalGitPath(admin.Stdout);
        var commonDir = CanonicalGitPath(common);
        if (!IsPathUnderRoot(adminDir, Path.Combine(commonDir, "worktrees"))
            || !AdminNames(adminDir, worktreePath)
            || head.Stdout.Trim() != refName
            || File.Exists(Path.Combine(adminDir, "locked"))
            || !File.Exists(Path.Combine(adminDir, "index")))
            return null;

        var completed = intent with { CreationComplete = true, GitDirectory = adminDir };
        await SaveMetadataAsync(completed, ct);
        _logger.LogWarning(
            "Healed worktree creation {CreationId} at {Path}: the checkout of {Branch} is complete, only its final save was missing",
            intent.CreationId, worktreePath, intent.Branch);
        return completed;
    }

    private async Task RollbackCreationAsync(WorktreeMetadata intent)
    {
        try
        {
            var saved = await FindMetadataByPathAsync(ResolveWorktreeRoot(false), intent.Path, CancellationToken.None);
            if (saved != intent || intent.CreationId is null)
                return;
            var git = new LandingGit(_cardFiles);
            var common = await git.CommonDirectoryAsync(intent.RepoPath, CancellationToken.None);
            var rows = LandingGit.ParseRegistrations((await git.RunAsync(intent.RepoPath,
                ["worktree", "list", "--porcelain", "-z"], CancellationToken.None)).Output);
            var matching = rows.Where(r => PathsEqual(r.Path, intent.Path)).ToArray();
            if (matching.Length == 1 && matching[0].Locked)
            {
                // CARD-1448 D-3: git left its `locked initializing` marker; the next CreateAsync
                // recovers it only if it is still an untouched interrupted add.
                _logger.LogWarning(
                    "Failed worktree creation {CreationId} at {Path} left a locked registration; rollback skipped",
                    intent.CreationId, intent.Path);
                return;
            }
            if (matching.Length != 1 || matching[0].Branch != "refs/heads/" + intent.Branch
                || matching[0].Head != intent.InitialSha || !Directory.Exists(intent.Path)
                || !PathsEqual(common, await git.CommonDirectoryAsync(intent.Path, CancellationToken.None))) return;
            var head = await git.RunAsync(intent.Path, ["symbolic-ref", "-q", "HEAD"], CancellationToken.None);
            var status = await git.StatusVerdictAsync(intent.Path, ["status", "--porcelain", "-z", "--untracked-files=all", "--ignored"], CancellationToken.None);
            if (!head.Succeeded || head.Output.Trim() != "refs/heads/" + intent.Branch
                || !status.Succeeded || status.Output.Length != 0) return;
            var remove = await git.RunAsync(intent.RepoPath, ["worktree", "remove", intent.Path], CancellationToken.None);
            if (!remove.Succeeded || Directory.Exists(intent.Path)) return;
            var remaining = await git.RunAsync(intent.RepoPath, ["worktree", "list", "--porcelain", "-z"], CancellationToken.None);
            if (!remaining.Succeeded || LandingGit.ParseRegistrations(remaining.Output)
                .Any(r => PathsEqual(r.Path, intent.Path) || r.Branch == "refs/heads/" + intent.Branch)) return;
            var delete = await git.RunAsync(intent.RepoPath,
                ["update-ref", "--no-deref", "-d", "refs/heads/" + intent.Branch, intent.InitialSha!], CancellationToken.None);
            if (delete.Succeeded) await DeleteMetadataForPathAsync(ResolveWorktreeRoot(false), intent.Path, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed creation retained for inspection at {Path}", intent.Path);
        }
    }

    private async Task<bool> IsRegisteredAsync(string repoPath, string worktreePath, CancellationToken ct)
    {
        try { return (await Open(repoPath).WorktreesAsync(ct)).Any(entry => PathsEqual(entry.Path, worktreePath)); }
        catch (GitCommandException) { return false; }
    }

    private static string DescribeGitStep(string command, GitCommandResult result)
    {
        var stderr = result.Stderr.Trim();
        return string.IsNullOrEmpty(stderr)
            ? $"{command} (exit {result.ExitCode})"
            : $"{command} (exit {result.ExitCode}): {stderr}";
    }

    /// <summary>
    /// <paramref name="path"/> asked by intent through <see cref="RunGitAsync"/>. With <paramref name="throwOnError"/>
    /// a failed command throws <see cref="RunGitAsync"/>'s own exception before the intent sees it.
    /// </summary>
    private IGitRepository Open(string path, bool throwOnError = false) =>
        new GitCommandRepository(new IntentRunner(this, throwOnError), path);

    private sealed class IntentRunner(WorktreeManager owner, bool throwOnError) : IGitCommandRunner
    {
        public async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            var result = await owner.RunGitAsync(repository, arguments, ct, throwOnError);
            return new LandingGitResult(result.ExitCode, result.Stdout, result.Stderr);
        }
    }

    private async Task<GitCommandResult> RunGitAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        CancellationToken ct,
        bool throwOnError = true,
        bool useInProcess = true,
        bool forceEnglish = false,
        string? gitDirectory = null,
        string? workTree = null,
        string? input = null,
        string? indexFile = null,
        Action? onUnconfirmedChild = null)
    {
        // Verb (and the worktree subcommand) only: arguments carry paths and branch names.
        using var span = ServerGitProcess.Span("worktree", arguments, "git " + (arguments.Count == 0 ? ""
            : arguments[0] == "worktree" && arguments.Count > 1 ? "worktree " + arguments[1] : arguments[0]));
        var mutating = arguments.Any(a => a is "add" or "remove" or "checkout-index" or "update-ref" or "read-tree" or "unlock");
        // Reads git answers without a word on stderr are answered in process when libgit2's answer is git's own
        // (InProcessGitReads; ANTIPHON_GIT_INPROCESS=off turns it off). A fresh repository handle per call, so
        // every check before a mutation still reads the repository as it is now.
        // A caller that throws on failure gets only successes from here: a non-zero answer runs git, so the throw
        // (and its message, git's stderr) is exactly as before.
        if (!mutating && useInProcess && gitDirectory is null && InProcessReadsEligible()
            && InProcessGitReads.TryAnswerSilently(workingDirectory, arguments) is { } answered
            && (!throwOnError || answered.ExitCode == 0))
        {
            ct.ThrowIfCancellationRequested();
            span?.SetTag("git.spawned", false);
            return new GitCommandResult(answered.ExitCode, answered.Output, "");
        }
        var budget = TimeoutFor(arguments);
        using var deadline = new CancellationTokenSource(budget, GitDeadlineClock);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);

        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        ServerGitProcess.DisableAutoMaintenance(psi);
        if (forceEnglish)
            psi.Environment["LC_ALL"] = "C";
        if (gitDirectory is not null)
            psi.Environment["GIT_DIR"] = gitDirectory;
        if (workTree is not null)
            psi.Environment["GIT_WORK_TREE"] = workTree;
        if (indexFile is not null)
            psi.Environment["GIT_INDEX_FILE"] = indexFile;
        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        _logger.LogDebug(
            "Running git {Arguments} in {WorkingDirectory} (timeout {TimeoutSeconds}s)",
            string.Join(" ", arguments),
            workingDirectory,
            budget.TotalSeconds);

        void LogChild(string line) => _logger.LogDebug("Worktree Git {Line}", line);
        using var owned = OperatingSystem.IsLinux() ? OwnedChildMarker.Create(LogChild) : null;
        if (!mutating) owned?.Apply(psi);
        var journal = mutating ? await RepositoryChildJournal.BeginGitAsync(workingDirectory, null, psi, owned, ct) : null;
        Process process;
        try
        {
            process = StartProcess(psi, journal is null ? Process.Start : journal.Start)
                ?? throw new InvalidOperationException("Failed to start git process.");
        }
        catch (Exception ex) when (journal is not null)
        {
            if (!journal.StartFailed(ex)) onUnconfirmedChild?.Invoke();
            throw;
        }
        var handedOff = false;
        GitCommandResult result;
        try
        {
            owned?.Attach(process, LogChild);
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            var streams = Task.WhenAll(stdout, stderr);
            try
            {
                if (journal is not null) await journal.StartedAsync(process, ct);
                if (input is not null)
                {
                    // A git that ends early closes its end; its exit code then says why.
                    try
                    {
                        await process.StandardInput.WriteAsync(input.AsMemory(), cts.Token);
                        process.StandardInput.Close();
                    }
                    catch (IOException) { }
                }
                await process.WaitForExitAsync(cts.Token);
                // Cancel the wait, not the reads. Cleanup must still distinguish pipe EOF
                // from a hook that kept the write end after Git exited.
                await streams.WaitAsync(cts.Token);
            }
            catch (Exception ex)
            {
                var drained = false;
                try
                {
                    handedOff = await new LandingGit().ReleaseChildAsync(process, owned, journal, null, [streams], LogChild);
                    drained = !handedOff;
                }
                catch (Exception cleanup)
                {
                    LogChild("repository_child_join_failed " + cleanup.GetType().Name);
                }
                if (drained) journal?.StreamsClosed();
                _cardFiles?.NoteServerGit(workingDirectory, arguments);
                if (ex is OperationCanceledException && !ct.IsCancellationRequested)
                    throw new GitCommandTimeoutException(
                        $"git {string.Join(" ", arguments)} timed out after {budget.TotalSeconds:0}s in {workingDirectory}");
                throw;
            }

            journal?.StreamsClosed();
            _cardFiles?.NoteServerGit(workingDirectory, arguments);
            result = new GitCommandResult(process.ExitCode, await stdout, await stderr);
        }
        finally
        {
            if (!handedOff)
            {
                journal?.Dispose();
                process.Dispose();
            }
            // A pipe that only a stranger holds is handed off too, but its fence is already gone.
            if (journal is { Removed: false }) onUnconfirmedChild?.Invoke();
        }

        if (throwOnError && result.ExitCode != 0)
        {
            _logger.LogError(
                "git {Arguments} failed (exit {ExitCode}): {StdErr}",
                string.Join(" ", arguments),
                result.ExitCode,
                result.Stderr);
            throw new InvalidOperationException(
                $"git {string.Join(" ", arguments)} failed with exit code {result.ExitCode}: {result.Stderr}");
        }

        return result;
    }

    private bool? _inProcessReads;

    /// <summary>Whether this runner's git children (plain <c>git</c>, the server's environment) read the repository
    /// libgit2 opens; worked out once per instance.</summary>
    private bool InProcessReadsEligible()
    {
        if (_inProcessReads is { } known) return known;
        bool eligible;
        try
        {
            var probe = new ProcessStartInfo("git");
            ServerGitProcess.DisableAutoMaintenance(probe);
            eligible = InProcessGitReads.Enabled && InProcessGitReads.ChildReadsSameRepository(probe);
        }
        catch (Exception) { eligible = false; }
        _inProcessReads = eligible;
        return eligible;
    }

    internal sealed record WorktreePorcelainEntry(
        string Path,
        string Branch,
        bool Locked = false,
        string? LockReason = null,
        bool Prunable = false,
        string? PrunableReason = null);

    private sealed record WorktreeMetadata(
        int SchemaVersion,
        string CardId,
        string RepoPath,
        string Path,
        string Branch,
        string BaseRef,
        DateTimeOffset CreatedAt,
        DateTimeOffset LastTouchedAt,
        DateTimeOffset? ResidueSince = null,
        Guid? CreationId = null,
        string? InitialSha = null,
        string? GitDirectory = null,
        bool CreationComplete = false,
        // CARD-0695: the tip of a kept branch when it was last attached again. Null for a branch this creation made.
        string? AttachedSha = null);

    private sealed record WorktreeMetadataRecord(string FilePath, WorktreeMetadata Metadata);

    private sealed record GitCommandResult(int ExitCode, string Stdout, string Stderr);
}
