using Antiphon.SessionRunner.Contracts;
using System.Diagnostics;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Exceptions;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// The worktree side of a delegated task's life: created at dispatch, merged back when the work
/// succeeds, removed when the merge lands.
///
/// Merging follows the repo convention — rebase then fast-forward, never a merge commit — and a
/// task merges into ITS PARENT'S branch, not master: integration happens once per level of the
/// tree, resolved by the one party (the sub-orchestrator) that knows what each child was supposed
/// to do. A conflict never auto-resolves: the task blocks and a Merge-role delegate gets the
/// conflict list.
/// CARD-1729 Phase 9: the project, card and park reads go through <see cref="IDelegationWorktreeStore"/>.
/// </summary>
public sealed class DelegationWorktreeService
{
    private readonly IRepositoryMutationLease? _leases;
    private readonly ILandingGit? _landingGit;
    private readonly IWorktreeManager _worktrees;
    private readonly IGitService _git;
    private readonly IGitWorkspace _gitWorkspace;
    private readonly GatedCommitService? _gated;
    private readonly ILogger<DelegationWorktreeService> _logger;
    private readonly SourceLandingAdmission? _sourceLanding;
    private readonly GitSettings? _gitSettings;
    private readonly IDelegationWorktreeStore? _store;
    private readonly IVerificationWorkspaceDirectory? _verificationWorkspaces;
    private readonly ISessionRunnerDirectory? _runners;
    private readonly DelegationSettings? _delegation;
    private readonly IOptionsMonitor<DelegationSettings>? _delegationMonitor;
    private readonly IDirectWorkspaceSlotClient? _directSlots;

    public DelegationWorktreeService(
        IWorktreeManager worktrees,
        IGitService git,
        ILogger<DelegationWorktreeService> logger,
        IGitWorkspace gitWorkspace,
        IRepositoryMutationLease? leases = null, ILandingGit? landingGit = null,
        SourceLandingAdmission? sourceLanding = null,
        IOptions<GitSettings>? gitSettings = null,
        IDelegationWorktreeStore? store = null,
        GatedCommitService? gatedCommit = null,
        IVerificationWorkspaceDirectory? verificationWorkspaces = null,
        ISessionRunnerDirectory? runners = null, IOptions<DelegationSettings>? delegationSettings = null,
        IOptionsMonitor<DelegationSettings>? delegationMonitor = null,
        IDirectWorkspaceSlotClient? directSlots = null)
    {
        _directSlots = directSlots;
        _verificationWorkspaces = verificationWorkspaces;
        _runners = runners;
        _delegation = delegationSettings?.Value;
        _delegationMonitor = delegationMonitor;
        _leases = leases;
        _sourceLanding = sourceLanding;
        _landingGit = landingGit;
        _worktrees = worktrees;
        _git = git;
        _logger = logger;
        _gitWorkspace = gitWorkspace;
        _gitSettings = gitSettings?.Value;
        _store = store;
        _gated = gatedCommit;
    }

    /// <summary>
    /// What happened to a finished Worktree task's branch. Exactly one of these is true, and the
    /// caller acts on which: Merged removes the worktree, Conflicted spawns a Merge task,
    /// LeftForHuman and Failed keep the branch alive and say so in the report.
    /// </summary>
    public sealed record MergeOutcome(
        MergeResult Result,
        IReadOnlyList<string> ConflictFiles,
        string? Detail);

    public enum MergeResult
    {
        /// <summary>Rebased onto the target and fast-forwarded it; the worktree is gone.</summary>
        Merged = 0,

        /// <summary>The delegate wrote nothing; Detail reports whether guarded cleanup completed.</summary>
        NothingToMerge = 1,

        /// <summary>Rebase hit conflicts (aborted cleanly); the worktree is intact for a Merge task.</summary>
        Conflicted = 2,

        /// <summary>No merge target was set — the branch is deliberately left for a human.</summary>
        LeftForHuman = 3,

        /// <summary>A git operation failed for a non-conflict reason; branch kept, nothing lost.</summary>
        Failed = 4,

        /// <summary>
        /// Legacy outcome retained for compatibility. Missing source alone no longer produces it
        /// and is never publication or deletion authority.
        /// </summary>
        AlreadyCleanedUp = 5,
    }

    /// <summary>The rebase half of an explicit land operation.</summary>
    public sealed record LandPreparation(
        bool Succeeded,
        bool Conflicted,
        bool BaseMoved,
        string? Target,
        string? Branch,
        string? Detail,
        IReadOnlyList<string> ConflictFiles);

    /// <summary>The fast-forward/push/cleanup half of an explicit land operation.</summary>
    public sealed record LandFinalization(bool Pushed, string? Sha, string? Detail, string? Residue = null);

    /// <summary>
    /// Legacy split API: refuses because it cannot establish the durable landing checkpoints.
    /// </summary>
    [Obsolete("Use AgentTaskLandingProtocol; legacy preparation has no durable authority.")]
    public Task<LandPreparation> PrepareLandAsync(AgentTask task, CancellationToken ct) =>
        Task.FromResult(new LandPreparation(false, false, false, null, null, "durable_landing_protocol_required", []));

    [Obsolete("Use AgentTaskLandingProtocol; legacy finalization has no durable authority.")]
    public Task<LandFinalization> FinalizeLandAsync(AgentTask task, string target, CancellationToken ct) =>
        Task.FromResult(new LandFinalization(false, null, "durable_landing_protocol_required"));

    public async Task<bool> KeptBranchExistsAsync(string repo, string branch, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branch) || !Directory.Exists(repo))
            return false;
        var exists = await GitAsync(repo, ct, "show-ref", "--verify", "--quiet", $"refs/heads/{branch}");
        return exists.Ok;
    }

    /// <summary>Snapshot one local branch as a full commit identity; unknown is never equality.</summary>
    public async Task<string?> ResolveKeptBranchTipAsync(string repo, string branch, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(branch) || !Directory.Exists(repo)) return null;
        try
        {
            var tip = SiblingWarningReducer.NormalizeTip(await Repo(repo).ResolveCommitAsync($"refs/heads/{branch}", ct));
            if (tip is null)
                _logger.LogWarning("Sibling tip observation unavailable (branch absent or not a commit)");
            return tip;
        }
        catch (Antiphon.GitApi.GitCommandException ex)
        {
            _logger.LogWarning("Sibling tip observation unavailable (exit {ExitCode})", ex.Result.ExitCode);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Sibling tip observation failed ({ExceptionType})", ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Strict historical ancestry of frozen full IDs, independent of patch equivalence.</summary>
    public async Task<bool> IsCommitAncestorAsync(
        string repo, string ancestorSha, string descendantSha, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (SiblingWarningReducer.NormalizeTip(ancestorSha) is not { } ancestor
            || SiblingWarningReducer.NormalizeTip(descendantSha) is not { } descendant
            || ancestor == descendant || !Directory.Exists(repo)) return false;
        try
        {
            return await Repo(repo).IsAncestorAsync(ancestor, descendant, ct);
        }
        catch (Antiphon.GitApi.GitCommandException ex)
        {
            _logger.LogWarning("Sibling ancestry observation unavailable (exit {ExitCode})", ex.Result.ExitCode);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning("Sibling ancestry observation failed ({ExceptionType})", ex.GetType().Name);
            return false;
        }
    }

    public enum CommitContainment { Contained, NotContained, Unknown }

    public sealed record CommitContainmentObservation(CommitContainment Result, string? Reason = null);

    /// <summary>Strict evidence about committed history; a merge or failed Git observation is unknown.</summary>
    public async Task<CommitContainmentObservation> ObserveContainmentAsync(
        string repo, string branch, string baseRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branch) || string.IsNullOrWhiteSpace(baseRef)
            || !Directory.Exists(repo))
            return new(CommitContainment.Unknown, "missing_ref_or_repository");
        try
        {
            if (await Repo(repo).IsAncestorAsync(branch, baseRef, ct)) return new(CommitContainment.Contained);
        }
        catch (Antiphon.GitApi.GitCommandException)
        {
            return new(CommitContainment.Unknown, "ancestry_error");
        }
        // `git cherry` omits merge commits. An off-target merge can therefore report only
        // equivalent linear patches while still carrying integration that was never landed.
        var merges = await GitAsync(repo, ct, "rev-list", "--max-count=1", "--min-parents=2",
            $"{baseRef}..{branch}");
        if (!merges.Ok) return new(CommitContainment.Unknown, "merge_inspection_error");
        if (!string.IsNullOrWhiteSpace(merges.StdOut))
            return new(CommitContainment.Unknown, "merge_range");
        // Git for Windows' `git cherry` refuses a long branch name ("unknown commit") once the ref
        // path passes ~260 characters, even with core.longpaths and packed refs, while rev-parse,
        // rev-list and merge-base resolve it. cherry compares the same commits given the tip's id.
        var tip = await GitAsync(repo, ct, "rev-parse", "--verify", branch + "^{commit}");
        if (!tip.Ok || tip.StdOut.Trim() is not { Length: 40 or 64 } tipSha) return new(CommitContainment.Unknown, "branch_resolution_error");
        var result = await GitAsync(repo, ct, "cherry", baseRef, tipSha);
        if (!result.Ok) return new(CommitContainment.Unknown, "cherry_error");
        var lines = result.StdOut.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (lines.Any(static line => !line.StartsWith('+') && !line.StartsWith('-')))
            return new(CommitContainment.Unknown, "cherry_output_invalid");
        return new(lines.Any(static line => line.StartsWith('+'))
            ? CommitContainment.NotContained : CommitContainment.Contained);
    }

    /// <summary>Compatibility predicate: only proven containment returns true.</summary>
    public async Task<bool> ContainsPatchesAsync(
        string repo, string branch, string baseRef, CancellationToken ct) =>
        (await ObserveContainmentAsync(repo, branch, baseRef, ct)).Result == CommitContainment.Contained;

    /// <summary>
    /// Historical ancestry helper. Prefer <see cref="ContainsPatchesAsync"/>; this remains so
    /// existing callers that have not been switched still compile, and now uses the same
    /// patch-aware predicate.
    /// </summary>
    public Task<bool> IsAncestorOfBaseAsync(
        string repo, string branch, string baseRef, CancellationToken ct) =>
        ContainsPatchesAsync(repo, branch, baseRef, ct);

    /// <summary>
    /// True when <paramref name="theRef"/> names a commit (<c>git rev-parse --verify --quiet
    /// &lt;ref&gt;^{commit}</c>). A missing directory, empty ref, or failed probe is false, not a throw.
    /// </summary>
    public async Task<bool> RefExistsAsync(string repo, string theRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(theRef) || !Directory.Exists(repo))
            return false;
        try
        {
            return await Repo(repo).ResolveCommitAsync(theRef, ct) is not null;
        }
        catch (Antiphon.GitApi.GitCommandException)
        {
            return false;
        }
    }

    /// <summary>Resolve an explicit dispatch ref to a full commit identity for sibling landing checks.</summary>
    public async Task<string?> ResolveCommitAsync(string repo, string revision, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(revision) || !Directory.Exists(repo)) return null;
        try
        {
            return SiblingWarningReducer.NormalizeTip(await Repo(repo).ResolveCommitAsync(revision, ct));
        }
        catch (Antiphon.GitApi.GitCommandException)
        {
            return null;
        }
    }

    /// <summary>Project, then Git settings, then <c>master</c>, probed as a commit in <paramref name="task"/>'s repo.</summary>
    public async Task<DefaultBranchProbe> ProbeConfiguredDefaultAsync(AgentTask task, CancellationToken ct)
    {
        var candidate = await ChooseConfiguredDefaultAsync(task, ct);
        var repo = task.RepoPath ?? "";
        return new DefaultBranchProbe(candidate, await RefExistsAsync(repo, candidate, ct));
    }

    public async Task<string> ChooseConfiguredDefaultAsync(AgentTask task, CancellationToken ct)
    {
        string? project = null;
        if (task.ProjectId is Guid projectId && _store is not null)
        {
            project = await _store.FindProjectBaseBranchAsync(projectId, ct);
        }

        return WorktreeBaseResolver.ChooseConfiguredDefault(project, _gitSettings?.DefaultBranch);
    }

    /// <summary>Tip, commit count, and subject of <paramref name="branch"/> above <paramref name="baseRef"/>.</summary>
    public async Task<KeptBranchInfo?> DescribeKeptBranchAsync(
        string repo, string branch, string baseRef, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(branch) || !Directory.Exists(repo))
            return null;
        var tip = await GitAsync(repo, ct, "rev-parse", "--short", branch);
        if (!tip.Ok)
            return null;
        var count = await GitAsync(repo, ct, "rev-list", "--count", $"{baseRef}..{branch}");
        _ = int.TryParse(count.StdOut.Trim(), out var commits);
        var subject = await GitAsync(repo, ct, "log", "-1", "--format=%s", branch);
        return new KeptBranchInfo(tip.StdOut.Trim(), commits, subject.StdOut.Trim());
    }

    /// <summary>RepoPath equal-or-within, either direction — two worktrees of one checkout share refs.</summary>
    internal static bool SharesRepo(string? left, string? right) =>
        !string.IsNullOrWhiteSpace(left)
        && !string.IsNullOrWhiteSpace(right)
        && (DelegationWorkspaceResolver.IsWithinRoot(left, right)
            || DelegationWorkspaceResolver.IsWithinRoot(right, left));

    private async Task<string> CardBranchAsync(AgentTask task, CancellationToken ct)
    {
        var stage = task.Kind == AgentTaskKind.Orchestrator ? "orch"
            : Enum.IsDefined(task.Role) ? task.Role.ToString().ToLowerInvariant() : null;
        var identifier = _store is not null && task.CardId is Guid cardId
            ? await _store.FindCardIdentifierAsync(cardId, ct)
            : null;
        return DelegateBranchName.Build(task.Id, identifier, stage);
    }

    internal async Task<string> MintBranchAsync(AgentTask task, CancellationToken ct)
    {
        var legacy = DelegateBranchName.Legacy(task.Id);
        if (_delegation?.CardBranchNames != true || task.SourceLandingOperationId is not null) return legacy;
        if (task.RunnerId is not null)
        {
            if (_runners is null) return legacy;
            try
            {
                var descriptor = await _runners.DescribeAsync(task.RunnerId, ct);
                if (descriptor?.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceCardBranchV1, StringComparer.Ordinal) != true)
                    return legacy;
                var liveCapabilities = await _runners.Resolve(task.RunnerId).GetCapabilitiesAsync(ct);
                if (liveCapabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceCardBranchV1, StringComparer.Ordinal) != true)
                    return legacy;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
            {
                _logger.LogWarning("Runner branch capability unavailable for task {TaskId}; using legacy name", task.Id);
                return legacy;
            }
        }
        return await CardBranchAsync(task, ct);
    }

    internal async Task<bool> HasKeptTaskBranchAsync(AgentTask task, CancellationToken ct)
    {
        if (task.RepoPath is null) return false;
        if (task.WorktreeBranch is not null) return await KeptBranchExistsAsync(task.RepoPath, task.WorktreeBranch, ct);
        if (await KeptBranchExistsAsync(task.RepoPath, DelegateBranchName.Legacy(task.Id), ct)) return true;
        var cardBranch = await CardBranchAsync(task, ct);
        return cardBranch != DelegateBranchName.Legacy(task.Id) && await KeptBranchExistsAsync(task.RepoPath, cardBranch, ct);
    }

    public sealed record KeptBranchInfo(string Tip, int CommitsAbove, string Subject);

    /// <summary>Resolve the caller's managed root without creating it.</summary>
    internal string ResolveWorktreeRoot(GitSettings settings) =>
        WorktreeRoots.Resolve(settings);

    /// <summary>Create or reuse the task's managed checkout; never infer publication here.</summary>
    internal async Task<RepositoryPreflight?> PreflightAsync(AgentTask task, CancellationToken ct)
    {
        if (_gitSettings is null || !IsOrdinaryPreflightTask(task)
            || _store is not null && await _store.IsParkedAsync(task.Id, ct))
            return null;
        var root = ResolveWorktreeRoot(_gitSettings);
        return RepositoryPreflight.Worktree(task.Id,
            Path.Combine(root, "card-task-" + DelegationReportFormatter.Short(task.Id)), await MintBranchAsync(task, ct));
    }

    internal static bool IsOrdinaryPreflightTask(AgentTask task) =>
        task.Workspace == WorkspaceMode.Worktree && task.Status == AgentTaskStatus.Queued
        && task.WorktreePath is null && task.WorktreeBranch is null
        && task.RepairSourceTaskId is null && task.SourceLandingOperationId is null
        && task.VerificationRound != VerificationRound.Interim;

    public async Task<WorktreeBaseDecision?> CreateForTaskAsync(AgentTask task, CancellationToken ct,
        string? startAtSha = null, ResolvedBase? cardBase = null, Guid? cardBaseTaskId = null,
        string? cardBaseBranch = null)
    {
        if (_leases is null || task.RepoPath is null)
            throw new ConflictException("repository_lease_required");
        var preflight = await PreflightAsync(task, ct);
        var owner = new RepositoryLeaseOwnerTag(task.Id, RepositoryLeasePurposes.WorktreeProvision);
        await using var lease = preflight is null
            ? await _leases.TryAcquireAsync(task.RepoPath, owner, ct)
            : await _leases.TryAcquirePreflightAsync(task.RepoPath, preflight, owner, ct);
        if (lease is null) throw new ConflictException("repository_busy");
        return await CreateForTaskAsync(task, lease, ct, startAtSha, cardBase, cardBaseTaskId, cardBaseBranch);
    }

    public async Task<WorktreeBaseDecision?> CreateForTaskAsync(AgentTask task, RepositoryLease lease,
        CancellationToken ct, string? startAtSha = null, ResolvedBase? cardBase = null,
        Guid? cardBaseTaskId = null, string? cardBaseBranch = null)
    {
        if (task.RepoPath is not { } repoPath)
            throw new ValidationException(nameof(task.RepoPath), "A worktree task needs a git repository.");
        if (_leases is null || _landingGit is null
            || !_leases.Owns(lease, await _landingGit.CommonDirectoryAsync(repoPath, ct)))
            throw new ConflictException("repository_lease_required");

        var identifier = $"task-{DelegationReportFormatter.Short(task.Id)}";

        if (task.SourceLandingOperationId is not null)
        {
            if (_sourceLanding is null) throw new ConflictException("verification_source_admission_unavailable");
            var source = await _sourceLanding.RequireSourceAsync(task, ct);
            await _sourceLanding.RequireSupportAsync(task.RunnerId, ct);
            // CARD-0604 D-19 (Cut B). A Mutation bound to a remote runner gets its snapshot
            // created THERE, at the exact published sha, by the runner's own git. Creating a
            // desktop worktree for it and then launching on server2 would hand the session a
            // path it cannot see, and leave the receipt with nothing to be about.
            if (task.RunnerId is not null)
            {
                if (_verificationWorkspaces is null)
                    throw new ConflictException("verification_source_admission_unavailable");
                var remote = _verificationWorkspaces.Resolve(task.RunnerId);
                var created = await remote.CreateAsync(repoPath, identifier, source.VerifiedSourceSha!, ct);
                task.WorktreePath = created.Coordinates.WorktreePath;
                task.WorktreeBranch = created.Coordinates.Branch;
                task.WorktreeBaseSha = source.VerifiedSourceSha;
                var validation = await remote.ValidateAsync(created.Coordinates, source.VerifiedSourceSha!, ct);
                if (!validation.Valid)
                    throw new ConflictException(validation.Reason ?? "verification_creation_identity_mismatch");
                var remoteJson = System.Text.Json.JsonSerializer.Serialize(created.Coordinates);
                if (task.VerificationCreationJson is not null && task.VerificationCreationJson != remoteJson)
                    throw new ConflictException("verification_creation_identity_mismatch");
                task.VerificationCreationJson = remoteJson;
                return null;
            }
            var snapshot = await _worktrees.CreateVerificationAsync(repoPath, identifier, source.VerifiedSourceSha!, lease, ct);
            task.WorktreePath = snapshot.Path;
            task.WorktreeBranch = snapshot.Branch;
            task.WorktreeBaseSha = source.VerifiedSourceSha;
            await ValidateVerificationAsync(task, lease, ct);
            return null;
        }

        // CARD-0824 S3 D-4. A Windows slot is the checkout: mint the branch in the repository and
        // leave a sentinel until the runner reports the slot path. No card-task directory.
        if (await WindowsSlotCheckoutAdmittedAsync(task, ct))
            return await RecordWindowsSlotPendingAsync(task, ct, startAtSha, cardBase, cardBaseTaskId, cardBaseBranch);

        var alreadyRecorded = !string.IsNullOrWhiteSpace(task.WorktreeBaseRef);
        // A retry owns its earlier checkout. Its recorded base is historical evidence and
        // must not be replaced by a newer same-card selection or an expired source ref.
        var adopted = (await _worktrees.ListAsync(repoPath, ct))
            .FirstOrDefault(w => w.CardId == identifier && !w.CreationIncomplete && Directory.Exists(w.Path));
        if (adopted is not null)
        {
            if (!_leases.AllowsWorktree(lease, adopted.Path, adopted.Branch))
                throw new ConflictException("verification_window_worktree_mismatch");
            task.WorktreePath = adopted.Path;
            task.WorktreeBranch = adopted.Branch;
            // A crash before coordinates were persisted gives no trustworthy historic
            // creation base. Keep it unknown instead of relabelling the current HEAD.
            return alreadyRecorded
                ? new WorktreeBaseDecision(
                    new ResolvedBase(task.WorktreeBaseRef!, task.WorktreeBaseSource, null),
                    NewlyRecorded: false)
                : null;
        }
        var resolved = await SelectBaseAsync(task, startAtSha, cardBase, ct);
        var decision = new WorktreeBaseDecision(resolved, NewlyRecorded: !alreadyRecorded);
        var baseRef = resolved.Ref;

        Dtos.WorktreeInfo info;
        var branch = await MintBranchAsync(task, ct);
        // CARD-0695: a kept branch may be attached again, and its name carries only eight digits of the task id.
        // show-ref exits 1 for an absent branch; any other failure proves nothing, so the owner is asked too.
        if (_store is not null
            && (await GitAsync(repoPath, ct, "show-ref", "--verify", "--quiet", $"refs/heads/{branch}")).ExitCode != 1
            && await _store.FindOtherBranchOwnerAsync(task.Id, branch, ct) is { } other)
            throw new ConflictException(
                $"Worktree branch already exists: {branch}, and belongs to task {other:N}; nothing removed. "
                + "Dispatch this work as a new task. If that task no longer needs the branch, run:\n"
                + $"git -C \"{repoPath}\" branch -m \"{branch}\" \"kept/{branch}\"\nthen retry the task.");
        try
        {
            info = await _worktrees.CreateAsync(repoPath, identifier, baseRef, lease, branch, ct);
        }
        catch (ConflictException ex)
        {
            // A crashed or requeued earlier attempt left its worktree behind. Same task, same
            // branch — reusing it preserves whatever the last attempt committed, which is exactly
            // what the handoff wants. CreateAsync already attached a kept branch whose directory is gone when that
            // was proven safe (CARD-0695); its refusal names the fact in the way and the operator's way out.
            var existing = (await _worktrees.ListAsync(repoPath, ct))
                .FirstOrDefault(w => w.CardId == identifier && Directory.Exists(w.Path));
            // CARD-1448: an interrupted add the manager could not recover is never this task's checkout.
            if (existing is { CreationIncomplete: true })
            {
                throw new ConflictException(
                    $"Worktree for task {DelegationReportFormatter.Short(task.Id)} is an incomplete creation "
                    + $"(interrupted worktree add) and is not adopted. {ex.Message}",
                    ex);
            }
            if (existing is null)
            {
                throw new ConflictException(
                    $"Worktree for task {DelegationReportFormatter.Short(task.Id)} could not be prepared. {ex.Message}",
                    ex);
            }

            // CARD-0695: nothing here says where this checkout started, so its base stays unknown.
            info = existing with { Reattached = true, InitialSha = null };
        }

        task.WorktreePath = info.Path;
        task.WorktreeBranch = info.Branch;
        var head = await _gitWorkspace.GetHeadShaAsync(info.Path, ct);
        // CARD-0695: a branch attached again keeps the base it started from. When this attempt selected another ref,
        // no recorded source fits that commit, so the base stays unknown, as for an adopted checkout.
        if (!alreadyRecorded && info.Reattached && (info.InitialSha is null || info.BaseRef != resolved.Ref))
        {
            _logger.LogInformation(
                "Task {ShortId}: kept branch {Branch} attached again at {Path} ({Sha}); it started at {InitialSha} from {BaseRef}, this attempt selected {SelectedRef}, so its base stays unknown",
                DelegationReportFormatter.Short(task.Id), info.Branch, info.Path, head, info.InitialSha, info.BaseRef, resolved.Ref);
            return null;
        }
        var baseSha = info.Reattached ? info.InitialSha : head;
        if (!alreadyRecorded)
        {
            task.WorktreeBaseRef = resolved.Ref;
            task.WorktreeBaseSource = resolved.Source;
            task.WorktreeBaseSha = baseSha;
            task.WorktreeBaseTaskId = resolved.Source switch
            {
                WorktreeBaseSource.Repair => task.RepairSourceTaskId,
                WorktreeBaseSource.CardCurrent => cardBaseTaskId,
                _ => null,
            };
            task.WorktreeBaseBranch = resolved.Source == WorktreeBaseSource.CardCurrent
                ? cardBaseBranch : null;
        }

        _logger.LogInformation(
            "Task {ShortId}: worktree at {Path} on {Branch} (base {BaseRef}, sha {Sha}, source {Source})",
            DelegationReportFormatter.Short(task.Id), info.Path, info.Branch, baseRef,
            task.WorktreeBaseSha ?? "(unknown)", resolved.Source);
        return decision with { RollbackCreationAsync = info.RollbackCreationAsync };
    }

    /// <summary>CARD-2140 S3b-3. The Worker roles a direct task may run in a desktop slot (Deploy and the internal roles never).</summary>
    internal static readonly IReadOnlySet<AgentTaskRole> DirectSlotRoles = new HashSet<AgentTaskRole>
    {
        AgentTaskRole.Plan, AgentTaskRole.TestDesign, AgentTaskRole.Code, AgentTaskRole.Review, AgentTaskRole.Debug,
        AgentTaskRole.Merge, AgentTaskRole.Docs, AgentTaskRole.Commit, AgentTaskRole.Custom, AgentTaskRole.Test,
        AgentTaskRole.Coverage, AgentTaskRole.Mutation, AgentTaskRole.Investigate,
    };

    private async Task<bool> WindowsSlotCheckoutAdmittedAsync(AgentTask task, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(task.RunnerId))
            return await DirectSlotAdmittedAsync(task, ct);
        // The slot flag is restart-only. The allow-list is live, so clearing it stops new sentinels.
        if (_delegation?.WorkspaceSlotsEnabled != true || _runners is null)
            return false;
        DelegationSettings settings;
        try
        {
            settings = _delegationMonitor?.CurrentValue ?? _delegation;
        }
        catch (OptionsValidationException)
        {
            return false;
        }

        RunnerDescriptor? runner;
        try
        {
            runner = await _runners.DescribeAsync(task.RunnerId, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Runner description unavailable for task {TaskId}; keeping the desktop checkout", task.Id);
            return false;
        }

        if (!WindowsSlotCheckout.IsWindows(runner)
            || runner?.Capabilities?.Features?.Contains(RunnerCapabilityFeatures.WorkspaceSlotV1, StringComparer.Ordinal) != true)
            return false;
        return WindowsSlotCheckout.DecideListed(settings, task).Slot;
    }

    /// <summary>
    /// CARD-2140 S2 (D-4), widened to every Worker role by S3b-3. A new direct (null runner) Worktree task leases a
    /// desktop slot from the direct runner when <see cref="DelegationSettings.DesktopWorkspaceSlotsEnabled"/> is on and
    /// that runner advertises <c>workspaceSlotV1</c> with a store. Read live, so turning it off stops new admissions.
    /// A task keeps its own checkout when it asked for one (<see cref="AgentTask.OwnWorktree"/>), is a SourceLanding
    /// verification snapshot, runs on a pinned agent, continues an existing or repaired branch, or is an Interim round.
    /// </summary>
    private async Task<bool> DirectSlotAdmittedAsync(AgentTask task, CancellationToken ct)
    {
        if (_directSlots is null || !DirectSlotRoles.Contains(task.Role) || task.Kind != AgentTaskKind.Worker
            || task.Workspace != WorkspaceMode.Worktree || task.OwnWorktree || task.SourceLandingOperationId is not null
            || task.AgentId is not null || task.WorktreeBranch is not null
            || task.RepairSourceTaskId is not null || task.VerificationRound == VerificationRound.Interim)
            return false;
        try
        {
            if ((_delegationMonitor?.CurrentValue ?? _delegation)?.DesktopWorkspaceSlotsEnabled != true)
                return false;
            var capabilities = await _directSlots.GetCapabilitiesAsync(ct);
            return capabilities?.WorkspaceStoreId is { } store && store != Guid.Empty
                && capabilities.Features?.Contains(RunnerCapabilityFeatures.WorkspaceSlotV1, StringComparer.Ordinal) == true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            _logger.LogWarning("Direct runner slots unavailable for task {TaskId} ({Error}); keeping the desktop checkout",
                task.Id, ex.GetType().Name);
            return false;
        }
    }

    private async Task<WorktreeBaseDecision> RecordWindowsSlotPendingAsync(
        AgentTask task, CancellationToken ct, string? startAtSha, ResolvedBase? cardBase,
        Guid? cardBaseTaskId, string? cardBaseBranch)
    {
        var alreadyRecorded = !string.IsNullOrWhiteSpace(task.WorktreeBaseRef);
        var resolved = await SelectBaseAsync(task, startAtSha, cardBase, ct);
        var branch = await MintBranchAsync(task, ct);
        var repo = task.RepoPath!;
        var full = "refs/heads/" + branch;
        var tip = await _landingGit!.RunAsync(repo, ["rev-parse", "--verify", "--quiet", full], ct);
        if (tip.ExitCode != 0)
        {
            var created = await _landingGit.RunAsync(repo, ["branch", "--", branch, resolved.Ref], ct);
            if (created.ExitCode != 0)
                throw new ConflictException("windows_slot_branch: " + created.Diagnostic);
            tip = await _landingGit.RunAsync(repo, ["rev-parse", full], ct);
        }

        var sha = tip.Output.Trim();
        if (!tip.Succeeded || sha.Length != 40)
            throw new ConflictException("windows_slot_branch");

        task.WorktreePath = WindowsSlotCheckout.Pending(task.Id);
        task.WorktreeBranch = branch;
        if (!alreadyRecorded)
        {
            task.WorktreeBaseRef = resolved.Ref;
            task.WorktreeBaseSource = resolved.Source;
            task.WorktreeBaseSha = sha;
            task.WorktreeBaseTaskId = resolved.Source switch
            {
                WorktreeBaseSource.Repair => task.RepairSourceTaskId,
                WorktreeBaseSource.CardCurrent => cardBaseTaskId,
                _ => null,
            };
            task.WorktreeBaseBranch = resolved.Source == WorktreeBaseSource.CardCurrent
                ? cardBaseBranch : null;
        }

        _logger.LogInformation(
            "Task {ShortId}: windows slot pending on {Branch} (base {BaseRef}, sha {Sha}); no card-task directory",
            DelegationReportFormatter.Short(task.Id), branch, resolved.Ref, sha);
        return new WorktreeBaseDecision(resolved, NewlyRecorded: !alreadyRecorded);
    }

    // Shared selection only: the legacy caller retains its checkout adoption and HEAD capture.
    internal async Task<ResolvedBase> SelectBaseAsync(AgentTask task, string? repairSha,
        ResolvedBase? cardBase, CancellationToken ct)
    {
        var probe = await ProbeConfiguredDefaultAsync(task, ct);
        return cardBase ?? WorktreeBaseResolver.Resolve(
            repairSha, task.WorktreeBaseRequestedRef, task.MergeTargetRef, probe);
    }

    /// <summary>
    /// The PreToolUse deny hook for a Windows placement, verbatim. Blocks the edit tools with
    /// exit code 2 — Claude Code feeds the stderr message back to the model — so "you are an
    /// orchestrator, delegate this" becomes an invariant instead of advice. powershell.exe (5.1)
    /// on purpose: always present on Windows and invocable identically from cmd or sh, whichever
    /// shell runs the hook. A Linux placement uses <see cref="LinuxDenyHookSettingsJson"/>;
    /// this command text stays the Windows one (CARD-1225).
    /// </summary>
    internal const string DenyHookSettingsJson = """
        {
          "hooks": {
            "PreToolUse": [
              {
                "matcher": "Edit|Write|MultiEdit|NotebookEdit",
                "hooks": [
                  {
                    "type": "command",
                    "command": "powershell -NoProfile -Command \"[Console]::Error.WriteLine('This session is an orchestrator: do not edit files yourself. Delegate the change with the antiphon-delegate skill (scripts/antiphon delegate create ...) and end your turn; the report will reach you.'); exit 2\""
                  }
                ]
              }
            ]
          }
        }
        """;

    /// <summary>
    /// CARD-1225. The same deny script as <see cref="DenyHookSettingsJson"/>, run by <c>pwsh</c>.
    /// The Linux runner image installs <c>pwsh</c> and has no <c>powershell</c> executable.
    /// </summary>
    internal static readonly string LinuxDenyHookSettingsJson = DenyHookSettingsJson.Replace(
        "\"command\": \"powershell -NoProfile -Command ",
        "\"command\": \"pwsh -NoProfile -Command ",
        StringComparison.Ordinal);

    /// <summary>
    /// Linux placement is the runner OS observed at create. When that was not observed, a Linux
    /// requirement is still Linux: the session cannot be admitted on Windows. Any other
    /// unobserved requirement keeps the Windows command, including historical rows.
    /// </summary>
    internal static bool UsesLinuxDenyHook(AgentTask task)
    {
        var observed = RunnerPlatformWire.Normalize(task.ObservedPlatform);
        if (observed == RunnerPlatformWire.Linux)
            return true;
        if (observed == RunnerPlatformWire.Windows)
            return false;
        return task.RequiredPlatform == RequiredPlatform.Linux;
    }

    internal static string DenyHookSettingsFor(AgentTask task) =>
        UsesLinuxDenyHook(task) ? LinuxDenyHookSettingsJson : DenyHookSettingsJson;

    private const string DenyHookRelativePath = ".claude/settings.local.json";

    public async Task ValidateVerificationAsync(AgentTask task, RepositoryLease lease, CancellationToken ct)
    {
        if (_landingGit is null || _leases is null || task.RepoPath is null || task.WorktreePath is null
            || task.WorktreeBranch != $"feat/card-task-{DelegationReportFormatter.Short(task.Id)}"
            || task.SourceLandingSha is null || task.WorktreeBaseSha != task.SourceLandingSha
            || task.VerificationCleanupSealJson is not null)
            throw new ConflictException("verification_creation_identity_mismatch");
        var common = await _landingGit.CommonDirectoryAsync(task.RepoPath, ct);
        if (!_leases.Owns(lease, common)) throw new ConflictException("repository_lease_required");
        // CARD-0659 (review 5de2b154). A runner-bound snapshot lives on the runner: WorktreePath is a
        // runner-side POSIX path that means nothing on this filesystem. Re-check the recorded
        // coordinates through that runner, exactly as creation did, never against the desktop.
        if (task.RunnerId is not null)
        {
            if (_verificationWorkspaces is null || task.VerificationCreationJson is null)
                throw new ConflictException("verification_creation_identity_mismatch");
            var recorded = System.Text.Json.JsonSerializer
                .Deserialize<global::Antiphon.SessionRunner.Contracts.VerificationCreationCoordinates>(task.VerificationCreationJson);
            if (recorded is null || recorded.CreationId == Guid.Empty
                || !string.Equals(recorded.WorktreePath, task.WorktreePath, StringComparison.Ordinal)
                || !string.Equals(recorded.Branch, task.WorktreeBranch, StringComparison.Ordinal))
                throw new ConflictException("verification_creation_identity_mismatch");
            var remote = await _verificationWorkspaces.Resolve(task.RunnerId)
                .ValidateAsync(recorded, task.SourceLandingSha, ct);
            if (!remote.Valid)
                throw new ConflictException(remote.Reason ?? "verification_creation_identity_mismatch");
            return;
        }

        var creation = await _worktrees.ReadVerificationCreationAsync(task.WorktreePath, ct);
        if (creation is null || creation.CreationId == Guid.Empty || creation.InitialSha != task.SourceLandingSha
            || creation.Branch != task.WorktreeBranch)
            throw new ConflictException("verification_creation_identity_mismatch");
        var repository = await _landingGit.CanonicalDirectoryAsync(task.RepoPath, ct);
        var path = await _landingGit.CanonicalDirectoryAsync(task.WorktreePath, ct);
        var admin = await _landingGit.RunAsync(path, ["rev-parse", "--absolute-git-dir"], ct);
        if (!admin.Succeeded) throw new ConflictException("verification_creation_identity_mismatch");
        var gitDirectory = await _landingGit.CanonicalDirectoryAsync(admin.Output.Trim(), ct);
        var coordinates = new global::Antiphon.SessionRunner.Contracts.VerificationCreationCoordinates(
            repository, common, path, gitDirectory, task.WorktreeBranch, creation.CreationId);
        var metadataCoordinates = coordinates with
        {
            RepositoryPath = await _landingGit.CanonicalDirectoryAsync(creation.RepositoryPath, ct),
            WorktreePath = await _landingGit.CanonicalDirectoryAsync(creation.WorktreePath, ct),
            WorktreeGitDirectory = await _landingGit.CanonicalDirectoryAsync(creation.GitDirectory, ct),
        };
        if (coordinates != metadataCoordinates)
            throw new ConflictException("verification_creation_identity_mismatch");
        var registrations = await _landingGit.RegistrationsAsync(repository, ct);
        var matches = registrations.Where(r => r.Branch == "refs/heads/" + task.WorktreeBranch).ToList();
        if (matches.Count != 1 || matches[0].Locked || matches[0].Prunable
            || await _landingGit.CanonicalDirectoryAsync(matches[0].Path, ct) != path
            || await _landingGit.HasActiveSequencerAsync(path, ct))
            throw new ConflictException("verification_creation_identity_mismatch");
        var head = await _landingGit.RunAsync(path, ["rev-parse", "--verify", "HEAD^{commit}"], ct);
        var symbolic = await _landingGit.RunAsync(path, ["symbolic-ref", "-q", "HEAD"], ct);
        var status = await _landingGit.StatusVerdictAsync(path, ["status", "--porcelain=v1", "-z", "--untracked-files=no", "--ignore-submodules=none"], ct);
        if (!head.Succeeded || head.Output.Trim() != task.SourceLandingSha || !symbolic.Succeeded
            || symbolic.Output.Trim() != "refs/heads/" + task.WorktreeBranch || !status.Succeeded || status.Output.Length != 0)
            throw new ConflictException("verification_snapshot_not_restored");
        var serialized = System.Text.Json.JsonSerializer.Serialize(coordinates);
        if (task.VerificationCreationJson is not null && task.VerificationCreationJson != serialized)
            throw new ConflictException("verification_creation_identity_mismatch");
        task.VerificationCreationJson = serialized;
    }

    /// <summary>
    /// Arm the deny hook in a task's OWN worktree — the only place it is ever written, because a
    /// settings file in a shared directory changes every session that runs there. The file is also
    /// added to the repo's shared git exclude so the merge-back's commit-all can never sweep the
    /// hook onto the target branch. Returns false (with a log) rather than failing the dispatch:
    /// an orchestrator without its guardrail still beats no orchestrator.
    /// </summary>
    public async Task<bool> ArmDenyHookAsync(AgentTask task, CancellationToken ct)
    {
        if (task.WorktreePath is not { } worktree || !Directory.Exists(worktree))
            return false;

        try
        {
            var settingsPath = Path.Combine(worktree, DenyHookRelativePath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(settingsPath))
            {
                // A tracked settings.local.json shouldn't exist (it's the personal-override file),
                // but clobbering whatever put it there is worse than skipping the hook.
                _logger.LogWarning(
                    "Task {ShortId}: {Path} already exists — deny hook NOT armed",
                    DelegationReportFormatter.Short(task.Id), settingsPath);
                return false;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
            await File.WriteAllTextAsync(settingsPath, DenyHookSettingsFor(task), ct);
            await EnsureGitExcludeAsync(worktree, DenyHookRelativePath, ct);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Task {ShortId}: could not arm the deny hook",
                DelegationReportFormatter.Short(task.Id));
            return false;
        }
    }

    /// <summary>
    /// Add <paramref name="relativePath"/> to the repo's shared info/exclude (worktrees share it
    /// via the common git dir). Without this, merge-back's `git add -A` commits the hook file onto
    /// the parent's branch — a settings file escaping its sandbox is exactly the failure the
    /// worktree placement exists to prevent.
    /// </summary>
    private async Task EnsureGitExcludeAsync(string worktree, string relativePath, CancellationToken ct)
    {
        var common = await GitAsync(worktree, ct, "rev-parse", "--git-common-dir");
        if (!common.Ok)
            return;

        var commonDir = common.StdOut.Trim();
        if (!Path.IsPathRooted(commonDir))
            commonDir = Path.GetFullPath(Path.Combine(worktree, commonDir));

        var excludePath = Path.Combine(commonDir, "info", "exclude");
        Directory.CreateDirectory(Path.GetDirectoryName(excludePath)!);
        var existing = File.Exists(excludePath) ? await File.ReadAllTextAsync(excludePath, ct) : string.Empty;
        if (existing.Split('\n').Any(l => l.Trim() == relativePath))
            return;

        var newline = existing.Length == 0 || existing.EndsWith('\n') ? string.Empty : "\n";
        await File.AppendAllTextAsync(excludePath, $"{newline}{relativePath}\n", ct);
    }

    /// <summary>
    /// Land the task's work on its merge target. Commit-all → rebase onto the target → fast-forward
    /// the target — and remove the worktree only when the target actually moved.
    /// </summary>
    public Task<MergeOutcome> TryMergeBackAsync(AgentTask task, CancellationToken ct) =>
        TryMergeBackCoreAsync(task, cleanupOnly: false, ct);

    /// <summary>Remove an unchanged task worktree without publishing unattributed work.</summary>
    public Task<MergeOutcome> TryCleanupNoChangeAsync(AgentTask task, CancellationToken ct) =>
        TryMergeBackCoreAsync(task, cleanupOnly: true, ct);

    private async Task<MergeOutcome> TryMergeBackCoreAsync(AgentTask task, bool cleanupOnly, CancellationToken ct)
    {
        if (DesktopWorkspaceCleanup.Reason(task) is { } desktopReason)
            return new MergeOutcome(MergeResult.LeftForHuman, [], desktopReason);
        if (task.Role == Domain.Enums.AgentTaskRole.Mutation || task.SourceLandingOperationId is not null)
            return new MergeOutcome(MergeResult.LeftForHuman, [], "Verification snapshot retained; no autosave or publication.");
        if (task.WorktreePath is not { } worktree || task.WorktreeBranch is not { } branch
            || task.RepoPath is not { } repo)
        {
            return new MergeOutcome(MergeResult.Failed, [], "The task has no worktree recorded.");
        }

        if (_leases is null || _landingGit is null)
            return new MergeOutcome(MergeResult.Failed, [], "repository_lease_required");
        await using var lease = await _leases.TryAcquireAsync(
            repo, new RepositoryLeaseOwnerTag(task.Id, RepositoryLeasePurposes.WorktreeSettlement), ct);
        if (lease is null) return new MergeOutcome(MergeResult.Failed, [], "repository_busy");
        // Missing registration is unknown, never evidence that this child merged.
        if (!await IsRegisteredWorktreeAsync(repo, worktree, ct))
            return new MergeOutcome(MergeResult.Failed, [], "source_registration_unknown");
        var symbolic = await _landingGit.RunAsync(worktree, ["symbolic-ref", "-q", "HEAD"], ct);
        if (!symbolic.Succeeded || symbolic.Output.Trim() != "refs/heads/" + branch)
            return new MergeOutcome(MergeResult.Failed, [], "source_branch_mismatch");
        var targetRef = task.MergeTargetRef is { } requested
            ? (requested.StartsWith("refs/heads/", StringComparison.Ordinal) ? requested : "refs/heads/" + requested) : null;
        string? targetBefore = null;
        string? targetCheckoutBefore = null;
        if (targetRef is not null)
        {
            targetBefore = await ReadCleanTargetAsync(repo, targetRef, ct);
            if (targetBefore is null || targetRef == "refs/heads/" + branch)
                return new MergeOutcome(MergeResult.Failed, [], "target_dirty_or_unknown");
            targetCheckoutBefore = await FindCheckoutOfBranchAsync(repo, targetRef[11..], ct);
        }

        // CARD-0527 D-3: set when the gated commit SUCCEEDED but its receipt was not yet readable.
        // The work is committed on the branch and the trailers travel with the rebase, so the merge
        // proceeds; only the receipt is deferred to a later recovery by operation id.
        string? receipt = null;
        string? WithReceipt(string? detail) => receipt is null ? detail
            : string.IsNullOrEmpty(detail) ? receipt : detail + "; " + receipt;

        try
        {
            // The delegate may have left uncommitted work — a report that says "done" with a dirty
            // tree is normal, not an error. Sweep it into the task branch first, through the
            // CARD-0527 ignore gate (held lease: we already own it).
            if (_gated is not null)
            {
                var trailers = new (string Key, string Value)[]
                {
                    ("antiphon", "true"),
                    ("antiphon-task", task.Id.ToString("D")),
                    ("antiphon-commit", "gated"),
                };
                var gated = await _gated.CommitAsync(
                    worktree,
                    pathspec: null,
                    $"task {DelegationReportFormatter.Short(task.Id)}: {task.Title}",
                    trailers,
                    lease,
                    ct);
                if (gated.Outcome is GatedCommitOutcome.IgnoreRulesChanged
                    or GatedCommitOutcome.IgnoredPathStaged)
                {
                    var named = string.Join(", ", gated.Refusals.Select(r => $"{r.Path} ({r.Rule})"));
                    return new MergeOutcome(
                        MergeResult.LeftForHuman, [],
                        $"Gated commit refused: {named}");
                }

                if (gated.Outcome == GatedCommitOutcome.CommitFailed)
                {
                    return new MergeOutcome(
                        MergeResult.Failed, [],
                        $"Committing the delegate's work failed: {gated.Stderr}");
                }
            }
            else
            {
                await _git.CommitAllChangesAsync(
                    worktree, $"task {DelegationReportFormatter.Short(task.Id)}: {task.Title}", ct);
            }
        }
        catch (CommitInspectionPendingException pending)
        {
            // Caught by name, before the generic catch: the commit exists. Reporting it as a failed
            // commit and stranding the branch is the wrong outcome (CARD-0527 D-3).
            _logger.LogWarning(
                "Gated commit receipt pending for task {TaskId} operation {OperationId} in {Worktree}; merging anyway.",
                task.Id, pending.OperationId, worktree);
            receipt = $"gated commit receipt pending (operation {pending.OperationId:D})";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new MergeOutcome(MergeResult.Failed, [], $"Committing the delegate's work failed: {ex.Message}");
        }

        if (task.MergeTargetRef is not { } target)
            return new MergeOutcome(MergeResult.LeftForHuman, [], WithReceipt($"Branch {branch} kept — no merge target was set."));

        // Nothing on the branch beyond the target means the delegate changed nothing (a read-only
        // investigation, or work it decided against). Don't leave an empty branch around.
        var source = await _landingGit.InspectAsync(new(task.Id, repo, worktree, "refs/heads/" + branch, targetRef!), ct);
        if (!source.Accepted) return new MergeOutcome(MergeResult.Failed, [], WithReceipt(source.Reason));
        var ahead = await GitAsync(worktree, ct, "rev-list", "--count", $"{targetBefore}..{source.Snapshot!.HeadSha}");
        if (ahead.Ok && ahead.StdOut.Trim() == "0")
        {
            var cleanup = await RemoveLocalAsync(task, target, targetBefore!, targetCheckoutBefore, lease, ct);
            return new MergeOutcome(MergeResult.NothingToMerge, [], WithReceipt(cleanup.IsClean
                ? "No changes beyond target; cleanup complete." : $"No changes beyond target; cleanup retained: {cleanup.Reason}"));
        }

        if (cleanupOnly)
            return new MergeOutcome(MergeResult.LeftForHuman, [], WithReceipt(
                AgentTaskService.IsLandResolverChild(task)
                    ? $"Branch {branch} kept — a land resolver child never merges back into {target}; only a reviewed land publishes."
                    : $"Branch {branch} kept — progress assessment permits no-change cleanup only."));

        // Rebase, never merge commits (repo convention). A conflict aborts cleanly: the worktree is
        // left exactly as the delegate finished it, which is what the Merge task needs to see.
        if (await ReadCleanTargetAsync(repo, targetRef!, ct) != targetBefore
            || await FindCheckoutOfBranchAsync(repo, targetRef![11..], ct) != targetCheckoutBefore)
            return new MergeOutcome(MergeResult.Failed, [], WithReceipt("target_changed"));
        var rebase = await GitAsync(worktree, ct, "-c", "rebase.autoStash=false", "-c", "rebase.updateRefs=false", "rebase", targetBefore!);
        if (!rebase.Ok)
        {
            var conflicts = await GitAsync(worktree, ct, "diff", "--name-only", "--diff-filter=U");
            var files = conflicts.StdOut
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            await GitAsync(worktree, ct, "rebase", "--abort");

            if (files.Count > 0)
                return new MergeOutcome(MergeResult.Conflicted, files, WithReceipt(rebase.StdErr.Trim()));

            return new MergeOutcome(MergeResult.Failed, [], WithReceipt($"Rebase onto {target} failed: {rebase.StdErr.Trim()}"));
        }

        var prepared = await _landingGit.InspectAsync(source.Snapshot!.Coordinates, ct);
        if (!prepared.Accepted || prepared.Snapshot!.GitDirectory != source.Snapshot.GitDirectory
            || rebase.RebaseHeadSha is null || prepared.Snapshot.HeadSha != rebase.RebaseHeadSha)
            return new MergeOutcome(MergeResult.Failed, [], WithReceipt("source_changed"));
        var advanced = await AdvanceTargetAsync(repo, prepared.Snapshot!.HeadSha, targetRef!, targetBefore!, targetCheckoutBefore, ct);
        if (advanced is { } failure)
            return new MergeOutcome(MergeResult.Failed, [], WithReceipt(failure));

        var removal = await RemoveLocalAsync(task, target, prepared.Snapshot.HeadSha, targetCheckoutBefore, lease, ct);
        var detail = $"{branch} → {target}";
        if (!removal.IsClean && removal.Residue is not null)
            detail += $"; cleanup incomplete: {removal.Reason}";
        return new MergeOutcome(MergeResult.Merged, [], WithReceipt(detail));
    }

    /// <summary>
    /// Fast-forward the captured target using expected-old-SHA CAS, or merge --ff-only in
    /// the same clean checkout captured before preparation. Returns null only after rechecking it.
    /// </summary>
    private async Task<string?> AdvanceTargetAsync(
        string repo, string sourceSha, string target, string expected, string? expectedCheckout, CancellationToken ct)
    {
        if (await ReadCleanTargetAsync(repo, target, ct) != expected) return "target_changed";
        try
        {
            if (!await Repo(repo).IsAncestorAsync(expected, sourceSha, ct)) return "target_not_fast_forward";
        }
        catch (Antiphon.GitApi.GitCommandException)
        {
            return "target_not_fast_forward";
        }
        var checkout = await FindCheckoutOfBranchAsync(repo, target[11..], ct);
        if (checkout != expectedCheckout) return "target_checkout_changed";
        var advance = checkout is null
            ? await GitAsync(repo, ct, "update-ref", "--no-deref", target, sourceSha, expected)
            : await GitAsync(checkout, ct, "-c", "merge.autoStash=false", "merge", "--ff-only", sourceSha);
        return advance.Ok && await ReadCleanTargetAsync(repo, target, ct) == sourceSha ? null : "target_advance_unconfirmed";
    }

    private async Task<string?> ReadCleanTargetAsync(string repo, string fullRef, CancellationToken ct)
    {
        if (!(await GitAsync(repo, ct, "check-ref-format", fullRef)).Ok) return null;
        if (_landingGit is null || (await _landingGit.RunAsync(repo, ["symbolic-ref", "-q", fullRef], ct)).ExitCode != 1) return null;
        var sha = await GitAsync(repo, ct, "rev-parse", "--verify", fullRef + "^{commit}");
        if (!sha.Ok) return null;
        var rows = (await _landingGit.RegistrationsAsync(repo, ct)).Where(r => r.Branch == fullRef).ToList();
        if (rows.Count > 1 || rows.Any(r => r.Locked || r.Prunable)) return null;
        foreach (var row in rows)
        {
            var path = await _landingGit.CanonicalDirectoryAsync(row.Path, ct);
            if (await _landingGit.HasActiveSequencerAsync(path, ct)) return null;
            var symbolic = await GitAsync(path, ct, "symbolic-ref", "-q", "HEAD");
            var status = await GitAsync(path, ct, "status", "--porcelain", "-z", "--untracked-files=all", "--ignore-submodules=none");
            var head = await GitAsync(path, ct, "rev-parse", "HEAD");
            if (!symbolic.Ok || symbolic.StdOut.Trim() != fullRef || !status.Ok || status.StdOut.Length != 0
                || !head.Ok || head.StdOut.Trim() != sha.StdOut.Trim()) return null;
        }
        return sha.StdOut.Trim();
    }

    /// <summary>
    /// True when <paramref name="worktree"/> still exists as this repo's registered worktree and
    /// git will actually run there. A missing directory, a missing .git, a prune leftover, or a
    /// stale gitdir is unknown source identity and cannot establish cleanup or merge success.
    /// </summary>
    private async Task<bool> IsRegisteredWorktreeAsync(string repo, string worktree, CancellationToken ct)
    {
        if (!Directory.Exists(worktree))
            return false;

        var gitMarker = Path.Combine(worktree, ".git");
        if (!File.Exists(gitMarker) && !Directory.Exists(gitMarker))
            return false;

        if (!await IsListedAsWorktreeAsync(repo, worktree, ct))
            return false;

        var inside = await GitAsync(worktree, ct, "rev-parse", "--is-inside-work-tree");
        return inside.Ok && inside.StdOut.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> IsListedAsWorktreeAsync(string repo, string worktree, CancellationToken ct)
    {
        if (_landingGit is null) return false;
        var wanted = await _landingGit.CanonicalDirectoryAsync(worktree, ct);
        var rows = await _landingGit.RegistrationsAsync(repo, ct);
        var matching = new List<LandingRegistration>();
        foreach (var row in rows)
        {
            if (!Directory.Exists(row.Path)) continue;
            var path = await _landingGit.CanonicalDirectoryAsync(row.Path, ct);
            if (string.Equals(path, wanted, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                matching.Add(row);
        }
        return matching.Count == 1 && !matching[0].Locked && !matching[0].Prunable;
    }

    /// <summary>Where <paramref name="branch"/> is currently checked out, if anywhere.</summary>
    private async Task<string?> FindCheckoutOfBranchAsync(string repo, string branch, CancellationToken ct)
    {
        if (_landingGit is null) throw new IOException("target_inspection_unavailable");
        var rows = (await _landingGit.RegistrationsAsync(repo, ct)).Where(r => r.Branch == "refs/heads/" + branch).ToList();
        if (rows.Count > 1 || rows.Any(r => r.Locked || r.Prunable)) throw new IOException("target_registration_unavailable");
        return rows.Count == 0 ? null : await _landingGit.CanonicalDirectoryAsync(rows[0].Path, ct);
    }

    private async Task<WorktreeRemoval> RemoveLocalAsync(AgentTask task, string target, string expectedTarget,
        string? expectedCheckout, RepositoryLease lease, CancellationToken ct)
    {
        var coordinates = new LandSourceCoordinates(task.Id, task.RepoPath!, task.WorktreePath!,
            "refs/heads/" + task.WorktreeBranch, target.StartsWith("refs/heads/", StringComparison.Ordinal) ? target : "refs/heads/" + target);
        try
        {
            var inspected = await _landingGit!.InspectAsync(coordinates, ct);
            if (!inspected.Accepted) return new(false, false, false, inspected.Reason ?? "source_unknown");
            var source = inspected.Snapshot!;
            return await _worktrees.TryRemoveAsync(new(WorktreeRemovalPurpose.LocalMerge, coordinates,
                source.CommonDirectory, source.GitDirectory, source.HeadSha, expectedTarget, null, lease,
                TargetCheckoutRecorded: true, TargetCheckoutPath: expectedCheckout), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The merge is done by now. Whatever stops the clean-up is residue and never a failed merge.
            _logger.LogWarning(ex, "Clean-up of task {ShortId}'s worktree {Worktree} failed",
                DelegationReportFormatter.Short(task.Id), task.WorktreePath);
            return new(false, false, false, "cleanup_failed: " + ex.GetType().Name);
        }
    }

    private sealed record GitResult(bool Ok, string StdOut, string StdErr, string? RebaseHeadSha = null, int ExitCode = -1);

    private Antiphon.GitApi.IGitRepository Repo(string path) =>
        _landingGit?.Open(path) ?? new Antiphon.GitApi.GitCommandRepository(new ProcessGitRunner(this), path);

    /// <summary>The intent questions' git commands through <see cref="GitAsync"/> when no landing runner is wired.</summary>
    private sealed class ProcessGitRunner(DelegationWorktreeService owner) : Antiphon.GitApi.IGitCommandRunner
    {
        public async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            var result = await owner.GitAsync(repository, ct, [.. arguments]);
            return new(result.ExitCode, result.StdOut, result.StdErr);
        }
    }

    private async Task<GitResult> GitAsync(string workingDirectory, CancellationToken ct, params string[] args)
    {
        if (_landingGit is not null)
        {
            var result = await _landingGit.RunAsync(workingDirectory, args, ct);
            return new(result.Succeeded, result.Output, result.Diagnostic, result.RebaseHeadSha, result.ExitCode);
        }
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        ServerGitProcess.DisableAutoMaintenance(psi);

        using var span = ServerGitProcess.Span("delegation", args);
        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start git.");
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try { await process.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        return new GitResult(process.ExitCode == 0, await stdout, await stderr, ExitCode: process.ExitCode);
    }
}
