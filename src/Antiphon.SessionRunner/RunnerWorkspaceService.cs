using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// CARD-0604 D-15. Creates and removes the runner-side MIRROR worktrees that remote ordinary tasks
/// run in. The desktop worktree stays canonical and the branch on origin is the unit of exchange,
/// so everything here operates on a commit that already exists remotely.
///
/// Every git process is a direct child of the runner process, started through
/// <see cref="ProcessStartInfo.ArgumentList"/> (no shell, no quoting), as the runner's own uid.
/// </summary>
public sealed partial class RunnerWorkspaceService
{
    private static readonly UTF8Encoding GitPathEncoding = new(false, throwOnInvalidBytes: true);

    // A mirror name is the dispatcher's own task-<short> form and nothing else: it becomes a
    // directory name the runner creates, so an unconstrained name is a path-traversal primitive.
    private static readonly Regex NamePattern = new(@"^task-[0-9a-f]{8}$", RegexOptions.Compiled);
    private static readonly Regex ShaPattern = new("^[0-9a-f]{40}$", RegexOptions.Compiled);
    private static readonly Regex BranchPattern = new(@"^[A-Za-z0-9._/-]{1,200}$", RegexOptions.Compiled);

    private readonly string _repository;
    private readonly RunnerRepositoryPolicy _policy;
    private readonly string _worktreeRoot;
    // CARD-0604 D-19: schema-2 creation metadata lives beside the worktree root, never inside a
    // snapshot -- the snapshot is the thing being removed, and its own record cannot go with it.
    private readonly string _verificationMetadataRoot;
    // CARD-1032: creation identity lives beside the worktrees, never inside one and never at a
    // path the mirror request names.
    private readonly string _bindingStateRoot;
    private readonly TimeSpan _timeout;
    // CARD-0604 D-19: the published branch a verification sha must be reachable from. Production
    // is master; it is a parameter only so the runner-side tests can stand up a scratch repo.
    private readonly string _publishedBranch;
    // CARD-0631 D-6: runner-owned, never request-controlled. Anonymous HTTPS reads work without the
    // deploy key, so a fresh volume is provisioned by the first mirror rather than at boot.
    internal const string DefaultCloneSource = "https://github.com/michal-ciechan/Antiphon.git";
    private readonly string _cloneSource;
    private readonly Func<ProcessStartInfo, Process?> _startProcess;
    // CARD-1032: the process that receives the request, never a value copied from the request.
    private string? _recipientRunnerId;
    private Guid _recipientStoreId;

    public RunnerWorkspaceService(string repository, string allowedCwd, TimeSpan? timeout = null,
        string publishedBranch = "master")
        : this(repository, allowedCwd, DefaultCloneSource, Process.Start, timeout, publishedBranch)
    {
    }

    /// <summary>
    /// CARD-0631 D-6/D-8 test seam: a local bare origin stands in for GitHub, and the process-start
    /// delegate lets a test fail or hold a git start without touching PATH or the installed git.
    /// </summary>
    internal RunnerWorkspaceService(string repository, string allowedCwd, string cloneSource,
        Func<ProcessStartInfo, Process?> startProcess, TimeSpan? timeout = null, string publishedBranch = "master")
        : this(new RunnerRepositoryPolicy(repository, cloneSource,
            Path.GetDirectoryName(repository) ?? repository, [cloneSource], true),
            allowedCwd, startProcess, timeout, publishedBranch)
    {
    }

    public RunnerWorkspaceService(RunnerRepositoryPolicy policy, string allowedCwd, TimeSpan? timeout = null,
        string publishedBranch = "master")
        : this(policy, allowedCwd, Process.Start, timeout, publishedBranch)
    {
    }

    internal RunnerWorkspaceService(RunnerRepositoryPolicy policy, string allowedCwd,
        Func<ProcessStartInfo, Process?> startProcess, TimeSpan? timeout = null, string publishedBranch = "master")
    {
        _policy = policy;
        _cloneSource = policy.PrimaryCloneSource;
        _startProcess = startProcess;
        _repository = policy.PrimaryPath;
        var roots = WorkspaceRoots(allowedCwd);
        _worktreeRoot = roots.Worktrees;
        _verificationMetadataRoot = roots.Allowed + "/verification-creations";
        _bindingStateRoot = roots.Allowed + "/workspace-bindings";
        _timeout = timeout ?? TimeSpan.FromMinutes(10);
        _publishedBranch = publishedBranch;
    }

    // Admission compares slash-normalized paths on every host, including Windows.
    internal static (string Allowed, string Worktrees) WorkspaceRoots(string allowedCwd)
    {
        var allowed = allowedCwd.Replace('\\', '/').TrimEnd('/');
        return (allowed, allowed + "/worktrees");
    }

    public string WorktreeRoot => _worktreeRoot;

    internal string? MirrorPath(string? name) => NamePattern.IsMatch(name ?? "") ? _worktreeRoot + "/" + name : null;

    internal string BindingStateRoot => _bindingStateRoot;

    /// <summary>Test seam. "before-add" runs after the intent file is visible and before git worktree add. "added" runs after the owned add is recorded.</summary>
    internal Action<string>? BindingPhaseCut { get; set; }

    internal RunnerWorkspaceBindingStore OpenBindingStore() => new(_bindingStateRoot);

    /// <summary>Names this process's runner and store. A bound mirror is refused until both are set.</summary>
    internal void BindRecipient(string runnerId, Guid runnerStoreId)
    {
        _recipientRunnerId = runnerId;
        _recipientStoreId = runnerStoreId;
    }

    internal RunnerWorkspaceUseGate? WorkspaceUseGate { get; set; }
    internal Func<Task>? WorkspaceAdmissionForTest { get; set; }

    /// <summary>CARD-1817. Shared with the maintenance pass. Null in a test that does not install one.</summary>
    internal RunnerRepositoryActivity? Activity { get; set; }

    /// <summary>
    /// CARD-1817. Extra environment applied to this service's git children before their own set-up (an inspection run
    /// then still strips and replaces every config key). Tests plant an invalid <c>GIT_CONFIG_COUNT</c> here, or
    /// isolate a world's config while keeping the real process starter, so reads are still answered in process.
    /// </summary>
    internal IReadOnlyDictionary<string, string>? GitEnvironmentForTest { get; set; }

    /// <summary>
    /// Called with the arguments of every git command this service runs, whether libgit2 answers it in process or a
    /// git child starts. A test counts git entries here instead of injecting a starter, which turns the in-process reads off.
    /// </summary>
    internal Action<string[]>? GitCallForTest { get; set; }

    internal TimeProvider PatchClock { get; set; } = TimeProvider.System;

    public async Task<PhoneHomeWorkspaceMirrorResponse> MirrorAsync(
        PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct)
    {
        // CARD-0824 S1: a slot lease never names a task-<id> directory, so it skips the per-path gate.
        if (request.Slot == true)
            return await MirrorSlotAsync(request, ct);
        // Keep the name guard before path construction for bound and legacy requests.
        var path = MirrorPath(request.Name) ?? throw new PhoneHomeAdmissionException(
            PhoneHomeProblemTypes.UnsupportedTarget, "Mirror name must be task-<8 hex>.", 409);
        await using var workspace = WorkspaceUseGate is null ? null :
            await WorkspaceUseGate.AcquireUseAsync(path, ct);
        if (WorkspaceAdmissionForTest is { } reached) await reached();
        return request.Binding is null
            ? await MirrorUnboundAsync(request, ct)
            : await MirrorBoundAsync(request, ct);
    }

    private async Task<PhoneHomeWorkspaceMirrorResponse> MirrorUnboundAsync(
        PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct)
    {
        if (!NamePattern.IsMatch(request.Name ?? ""))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Mirror name must be task-<8 hex>.", 409);
        if (!ShaPattern.IsMatch(request.Sha ?? ""))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Mirror sha must be 40 lowercase hex characters.", 409);
        if (!BranchPattern.IsMatch(request.Branch ?? "") || request.Branch!.Contains("..", StringComparison.Ordinal))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Mirror branch name is not admitted.", 409);

        var (repository, cloneSource, named, secondary) = ResolveRepository(request.Repository);
        var path = _worktreeRoot + "/" + request.Name;
        if (Directory.Exists(path))
        {
            if (named)
                await VerifyOriginAsync(repository, cloneSource, ct);
            // Idempotent for a redispatch of the same task: the mirror is only reused when it is
            // already on the exact commit asked for, never adopted at some other tip.
            var existing = await GitAsync(path, ct, "rev-parse", "HEAD");
            if (existing.ExitCode == 0 && existing.Stdout.Trim() == request.Sha)
            {
                if (!named || PathsEqual(await OwningRepositoryAsync(path, ct), repository))
                    return new PhoneHomeWorkspaceMirrorResponse(path);
            }
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget,
                $"A mirror already exists at {path} at a different commit.",
                409);
        }

        await EnsureRepositoryAsync(repository, cloneSource, named, ct);
        if (secondary && _policy.ProbeSecondaryPushAccess)
            await ProbePushAccessAsync(repository, cloneSource, ct);

        var fetch = await GitAsync(repository, ct, "fetch", "origin", request.Branch!);
        if (fetch.ExitCode != 0)
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Mirror fetch failed: " + Tail(fetch.Stderr), 409);

        // G-27: the fetched tip must be exactly the sha the desktop pushed. A branch that moved
        // between the push and the mirror would silently run the session on someone else's commit.
        var tip = await GitAsync(repository, ct, "rev-parse", "FETCH_HEAD");
        if (tip.ExitCode != 0 || tip.Stdout.Trim() != request.Sha)
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget,
                $"Fetched tip of {request.Branch} is not {request.Sha}.",
                409);

        Filesystem("create the worktree root", () => Directory.CreateDirectory(_worktreeRoot));
        var add = await GitAsync(repository, ct, "worktree", "add", "-B", request.Branch!, path, request.Sha!);
        if (add.ExitCode != 0)
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Mirror creation failed: " + Tail(add.Stderr), 409);

        var head = await GitAsync(path, ct, "rev-parse", "HEAD");
        if (head.ExitCode != 0 || head.Stdout.Trim() != request.Sha)
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Mirror HEAD is not the requested sha.", 409);

        return new PhoneHomeWorkspaceMirrorResponse(path);
    }

    /// <summary>
    /// CARD-1032. A binding request never adopts a directory that already existed, including one
    /// that happens to be on the same sha or the same short name. Recovery adopts a directory only
    /// when its git-dir owner stamp matches the task id and creation generation written before
    /// creation. An exact preparation replay returns the stored binding only while that generation
    /// is still present, registered, and at the recorded HEAD. A changed preparation is refused
    /// without rewriting the record. An absent or stale generation is <c>stale_mirror_binding</c>;
    /// another task's tree is <c>foreign_mirror_owner</c>. Neither mints a new generation.
    /// A request whose runner or store is not this recipient is <c>runner_store_mismatch</c>
    /// before any directory, intent, or completed binding is written.
    /// </summary>
    private async Task<PhoneHomeWorkspaceMirrorResponse> MirrorBoundAsync(
        PhoneHomeWorkspaceMirrorRequest request, CancellationToken ct)
    {
        if (!NamePattern.IsMatch(request.Name ?? ""))
            throw Refuse("Mirror name must be task-<8 hex>.");
        if (!ShaPattern.IsMatch(request.Sha ?? ""))
            throw Refuse("Mirror sha must be 40 lowercase hex characters.");
        if (!BranchPattern.IsMatch(request.Branch ?? "") || request.Branch!.Contains("..", StringComparison.Ordinal))
            throw Refuse("Mirror branch name is not admitted.");

        var binding = request.Binding ?? throw Refuse("Mirror binding is required.");
        if (binding.TaskId == Guid.Empty)
            throw Refuse("Mirror binding task id is required.");
        if (binding.PreparationId == Guid.Empty)
            throw Refuse("Mirror binding preparation id is required.");
        if (binding.Attempt < 1)
            throw Refuse("Mirror binding attempt is required.");
        if (string.IsNullOrWhiteSpace(binding.RunnerId))
            throw Refuse("Mirror binding runner id is required.");
        if (string.IsNullOrWhiteSpace(binding.RunnerStoreId))
            throw Refuse("Mirror binding store id is required.");
        if (string.IsNullOrWhiteSpace(_recipientRunnerId)
            || _recipientStoreId == Guid.Empty
            || !string.Equals(binding.RunnerId, _recipientRunnerId, StringComparison.Ordinal)
            || !Guid.TryParse(binding.RunnerStoreId, out var requestedStore)
            || requestedStore != _recipientStoreId)
            throw Refuse("runner_store_mismatch");
        var sourceRef = string.IsNullOrWhiteSpace(binding.SourceFullRef)
            ? "refs/heads/" + request.Branch
            : binding.SourceFullRef;
        if (!string.Equals(sourceRef, "refs/heads/" + request.Branch, StringComparison.Ordinal))
            throw Refuse("Mirror binding source ref does not match the branch.");
        var expectedName = "task-" + binding.TaskId.ToString("N")[..8];
        if (!string.Equals(request.Name, expectedName, StringComparison.Ordinal))
            throw Refuse("Mirror name does not match the task id.");

        var (repository, cloneSource, named, secondary) = ResolveRepository(request.Repository);
        var store = OpenBindingStore();
        var path = (_worktreeRoot + "/" + request.Name).Replace('\\', '/');
        var read = store.Read(binding.PreparationId);
        if (read.Kind == BindingReadKind.Unreadable)
            throw Refuse("Mirror binding record is unreadable.");
        if (read.Record is { } existing)
        {
            if (!SamePreparation(existing, binding, request, cloneSource, sourceRef))
                throw Refuse("Mirror binding does not match the stored preparation.");
            if (read.Kind == BindingReadKind.Complete)
            {
                await RequireCurrentGenerationAsync(store, existing, ct);
                return ToBindingResponse(existing);
            }
            if (existing.TreeExistedAtIntent)
                throw Refuse("A pre-existing mirror cannot be enrolled.");
            if (read.Kind == BindingReadKind.Added || Directory.Exists(path))
            {
                if (!await OwnedCreationMatchesAsync(store, existing, path, ct))
                    throw Refuse("foreign_mirror_owner");
                await VerifyBoundHeadAsync(path, request.Sha!, ct);
                if (!await RegisteredOnceAsync(path, ct))
                    throw Refuse("foreign_mirror_owner");
                if (read.Kind == BindingReadKind.Intent)
                    store.MarkAdded(binding.PreparationId);
                BindingPhaseCut?.Invoke("added");
                return ToBindingResponse(await CompleteBoundAsync(store, existing, path, ct));
            }

            BindingPhaseCut?.Invoke("before-add");
            await CreateBoundWorktreeAsync(repository, cloneSource, named, secondary, request, path, ct);
            await StampOwnedCreationAsync(store, existing, path, ct);
            store.MarkAdded(binding.PreparationId);
            BindingPhaseCut?.Invoke("added");
            return ToBindingResponse(await CompleteBoundAsync(store, existing, path, ct));
        }

        if (Directory.Exists(path))
        {
            store.WriteIntent(NewBindingRecord(binding, request, cloneSource, sourceRef, path, Guid.NewGuid(), treeExisted: true));
            throw Refuse("A pre-existing mirror cannot be enrolled.");
        }

        var created = NewBindingRecord(binding, request, cloneSource, sourceRef, path, Guid.NewGuid(), treeExisted: false);
        store.WriteIntent(created);
        BindingPhaseCut?.Invoke("before-add");
        await CreateBoundWorktreeAsync(repository, cloneSource, named, secondary, request, path, ct);
        await StampOwnedCreationAsync(store, created, path, ct);
        store.MarkAdded(created.PreparationId);
        BindingPhaseCut?.Invoke("added");
        return ToBindingResponse(await CompleteBoundAsync(store, created, path, ct));
    }

    private async Task CreateBoundWorktreeAsync(
        string repository, string cloneSource, bool named, bool secondary,
        PhoneHomeWorkspaceMirrorRequest request, string path, CancellationToken ct)
    {
        await EnsureRepositoryAsync(repository, cloneSource, named, ct);
        if (secondary && _policy.ProbeSecondaryPushAccess)
            await ProbePushAccessAsync(repository, cloneSource, ct);

        var fetch = await GitAsync(repository, ct, "fetch", "origin", request.Branch!);
        if (fetch.ExitCode != 0)
            throw Refuse("Mirror fetch failed: " + Tail(fetch.Stderr));
        var tip = await GitAsync(repository, ct, "rev-parse", "FETCH_HEAD");
        if (tip.ExitCode != 0 || tip.Stdout.Trim() != request.Sha)
            throw Refuse($"Fetched tip of {request.Branch} is not {request.Sha}.");

        Filesystem("create the worktree root", () => Directory.CreateDirectory(_worktreeRoot));
        var add = await GitAsync(repository, ct, "worktree", "add", "-B", request.Branch!, path, request.Sha!);
        if (add.ExitCode != 0)
            throw Refuse("Mirror creation failed: " + Tail(add.Stderr));
        await VerifyBoundHeadAsync(path, request.Sha!, ct);
    }

    private async Task VerifyBoundHeadAsync(string path, string sha, CancellationToken ct)
    {
        var head = await GitAsync(path, ct, "rev-parse", "HEAD");
        if (head.ExitCode != 0 || head.Stdout.Trim() != sha)
            throw Refuse("Mirror HEAD is not the requested sha.");
    }

    private async Task StampOwnedCreationAsync(
        RunnerWorkspaceBindingStore store, RunnerWorkspaceBindingRecord record, string path, CancellationToken ct)
    {
        var gitDirectory = await TryGitDirectoryAsync(path, ct) ?? throw Refuse("foreign_mirror_owner");
        store.WriteOwnerStamp(gitDirectory, record);
    }

    private async Task<bool> OwnedCreationMatchesAsync(
        RunnerWorkspaceBindingStore store, RunnerWorkspaceBindingRecord record, string path, CancellationToken ct)
    {
        var gitDirectory = await TryGitDirectoryAsync(path, ct);
        return gitDirectory is not null && store.OwnerStampMatches(gitDirectory, record);
    }

    /// <summary>
    /// The completed shortcut is valid only while this creation generation is still the physical
    /// tree: directory, registration, recorded HEAD and admin paths, and the owner stamp. Absence
    /// refuses <c>stale_mirror_binding</c> and does not open a new generation for the same preparation.
    /// </summary>
    private async Task RequireCurrentGenerationAsync(
        RunnerWorkspaceBindingStore store, RunnerWorkspaceBindingRecord record, CancellationToken ct)
    {
        var path = record.WorktreePath.Replace('\\', '/');
        if (!Directory.Exists(path)
            || !await OwnedCreationMatchesAsync(store, record, path, ct)
            || !await RegisteredOnceAsync(path, ct))
            throw Refuse("stale_mirror_binding");
        var head = await GitAsync(path, ct, "rev-parse", "HEAD");
        if (head.ExitCode != 0 || head.Stdout.Trim() != record.CreationBaselineSha)
            throw Refuse("stale_mirror_binding");
        var common = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
        var gitDir = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-dir");
        if (common.ExitCode != 0 || gitDir.ExitCode != 0
            || !PathsEqual(common.Stdout.Trim(), record.CommonDirectory)
            || !PathsEqual(gitDir.Stdout.Trim(), record.GitDirectory))
            throw Refuse("stale_mirror_binding");
    }

    private async Task<string?> TryGitDirectoryAsync(string path, CancellationToken ct)
    {
        if (!Directory.Exists(path))
            return null;
        var gitDir = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-dir");
        if (gitDir.ExitCode != 0 || string.IsNullOrWhiteSpace(gitDir.Stdout))
            return null;
        return gitDir.Stdout.Trim().Replace('\\', '/');
    }

    private async Task<bool> RegisteredOnceAsync(string path, CancellationToken ct)
    {
        var list = await GitAsync(path, ct, "worktree", "list", "--porcelain");
        if (list.ExitCode != 0)
            return false;
        var count = 0;
        foreach (var line in list.Stdout.Replace("\r\n", "\n").Split('\n'))
        {
            if (!line.StartsWith("worktree ", StringComparison.Ordinal))
                continue;
            if (PathsEqual(line["worktree ".Length..].Trim(), path))
                count++;
        }

        return count == 1;
    }

    private async Task<RunnerWorkspaceBindingRecord> CompleteBoundAsync(
        RunnerWorkspaceBindingStore store, RunnerWorkspaceBindingRecord record, string path, CancellationToken ct)
    {
        var common = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
        var gitDir = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-dir");
        var commonText = common.ExitCode == 0 ? common.Stdout.Trim().Replace('\\', '/') : "";
        var gitText = gitDir.ExitCode == 0 ? gitDir.Stdout.Trim().Replace('\\', '/') : "";
        if (commonText.Length == 0 || gitText.Length == 0)
            throw Refuse("Mirror binding directories could not be read.");
        record.WorktreePath = path.Replace('\\', '/');
        record.CommonDirectory = commonText;
        record.GitDirectory = gitText;
        record.Phase = RunnerWorkspaceBindingStore.Complete;
        record.TreeExistedAtIntent = false;
        store.WriteComplete(record);
        return record;
    }

    private static RunnerWorkspaceBindingRecord NewBindingRecord(
        PhoneHomeWorkspaceMirrorBinding binding, PhoneHomeWorkspaceMirrorRequest request, string repositoryIdentity,
        string sourceRef, string path, Guid bindingId, bool treeExisted) => new()
    {
        TaskId = binding.TaskId,
        Attempt = binding.Attempt,
        PreparationId = binding.PreparationId,
        RunnerId = binding.RunnerId,
        RunnerStoreId = binding.RunnerStoreId ?? "",
        BindingId = bindingId,
        RepositoryIdentity = repositoryIdentity,
        Branch = request.Branch ?? "",
        Name = request.Name ?? "",
        SourceFullRef = sourceRef,
        CreationBaselineSha = request.Sha ?? "",
        WorktreePath = path,
        TreeExistedAtIntent = treeExisted,
        CreationGeneration = bindingId,
    };

    private static bool SamePreparation(
        RunnerWorkspaceBindingRecord stored, PhoneHomeWorkspaceMirrorBinding binding,
        PhoneHomeWorkspaceMirrorRequest request, string repositoryIdentity, string sourceRef) =>
        stored.TaskId == binding.TaskId
        && stored.Attempt == binding.Attempt
        && stored.PreparationId == binding.PreparationId
        && string.Equals(stored.RunnerId, binding.RunnerId, StringComparison.Ordinal)
        && string.Equals(stored.RunnerStoreId, binding.RunnerStoreId, StringComparison.Ordinal)
        && string.Equals(stored.Branch, request.Branch, StringComparison.Ordinal)
        && string.Equals(stored.CreationBaselineSha, request.Sha, StringComparison.Ordinal)
        && string.Equals(stored.SourceFullRef, sourceRef, StringComparison.Ordinal)
        && string.Equals(stored.Name, request.Name, StringComparison.Ordinal)
        && string.Equals(stored.RepositoryIdentity, repositoryIdentity, StringComparison.Ordinal);

    private static PhoneHomeWorkspaceMirrorResponse ToBindingResponse(RunnerWorkspaceBindingRecord record) =>
        new(record.WorktreePath.Replace('\\', '/'), new CompletedCardWorkspaceBinding(
            record.TaskId,
            record.Attempt,
            record.BindingId,
            record.PreparationId,
            record.RunnerId,
            record.RunnerStoreId,
            record.RepositoryIdentity,
            record.CommonDirectory.Replace('\\', '/'),
            record.GitDirectory.Replace('\\', '/'),
            record.WorktreePath.Replace('\\', '/'),
            record.SourceFullRef,
            record.CreationBaselineSha));

    /// <summary>
    /// CARD-0631 D-6/D-7. A fresh runner volume has no repository at all, so the first mirror
    /// provisions it with an anonymous blobless clone of the runner-owned source. Anything already
    /// holding a <c>.git</c> (directory or gitfile) is the repository and git validates it on fetch;
    /// it is never recloned because HEAD moved. Only an absent or empty destination is cloned into:
    /// a file, or a directory with someone else's content in it, is refused and left exactly as
    /// found. The dispatcher's mutation lock already serializes mirrors, so no second lock here.
    /// </summary>
    private (string Path, string Source, bool Named, bool Secondary) ResolveRepository(string? requested)
    {
        if (requested is null)
            return (_repository, _cloneSource, false, false);
        if (!RepositoryCloneSource.TryNormalize(requested, out var identity)
            || !RepositoryCloneSource.TryNormalize(_cloneSource, out var primary)
            || !RepositoryCloneSource.IsAdmitted(identity, _policy.AllowedCloneSources, primary))
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.RepositoryNotAdmitted,
                "Repository is not admitted by this runner.", 409);
        if (identity == primary)
            return (_repository, primary, true, false);
        if (!RepositoryCloneSource.TryDeriveName(identity, out var name))
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.RepositoryNotAdmitted,
                "Repository has no admitted checkout name.", 409);
        return (Path.Combine(_policy.RepositoriesRoot, name), identity, true, true);
    }

    private async Task VerifyOriginAsync(string repository, string requested, CancellationToken ct)
    {
        var origin = await GitAsync(repository, ct, "remote", "get-url", "origin");
        var found = "";
        var hasIdentity = origin.ExitCode == 0
            && RepositoryCloneSource.TryNormalize(origin.Stdout, out found);
        if (hasIdentity && found == requested)
            return;
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.RepositoryMismatch,
            $"Runner checkout {repository} has origin '{(hasIdentity ? found : "<invalid origin>")}', expected '{requested}'.", 409);
    }

    private async Task ProbePushAccessAsync(string repository, string identity, CancellationToken ct)
    {
        var pushUrl = await GitAsync(repository, ct, "remote", "get-url", "--push", "origin");
        var category = PushProbeCategory.Unknown;
        if (pushUrl.ExitCode == 0 && pushUrl.Stdout.Trim().Length > 0)
        {
            // Use receive-pack to check write access. A read through the push URL also succeeds
            // for public repositories when the deploy key has no permission to push.
            // The random destination cannot overlap a task branch, and -- keeps the URL positional.
            var probeRef = "HEAD:refs/heads/antiphon-push-access-probe-" + Guid.NewGuid().ToString("N");
            var probe = await GitAsync(repository, ct, "push", "--dry-run", "--no-verify", "--porcelain", "--",
                pushUrl.Stdout.Trim(), probeRef);
            if (probe.ExitCode == 0)
                return;
            category = PushProbeOutcome.Classify(probe.ExitCode, probe.Stderr);
        }
        Serilog.Log.Warning("Runner cannot push to {RepositoryIdentity} ({PushProbeCategory})", identity, category);
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.RepositoryPushUnauthorized,
            $"Runner cannot push to {identity} ({category}): {PushProbeOutcome.Remedy(category)}", 409);
    }

    // Mirror creation is serialized by the dispatcher. Set the shared config once per
    // runner-owned clone, including existing volumes. This also covers delegates' own Git.
    private readonly HashSet<string> _preparedRepositories = new(StringComparer.Ordinal);

    private async Task EnsureRepositoryAsync(string repository, string cloneSource, bool named, CancellationToken ct)
    {
        await CloneIfAbsentAsync(repository, cloneSource, ct);
        if (named)
            await VerifyOriginAsync(repository, cloneSource, ct);
        if (_preparedRepositories.Contains(repository)) return;
        if (Filesystem("inspect runner packs", () => RunnerRepositoryMaintenance.HasPromisorPacks(Path.Combine(repository, ".git"))))
        {
            var config = await GitAsync(repository, ct, "config", "--local", "gc.pruneExpire", RunnerRepositoryMaintenance.PromisorPrune);
            if (config.ExitCode != 0)
                throw Refuse("Could not protect promisor history from Git object expiry.");
        }
        _preparedRepositories.Add(repository);
    }

    private async Task CloneIfAbsentAsync(string repository, string cloneSource, CancellationToken ct)
    {
        var dotGit = Path.Combine(repository, ".git");
        if (Directory.Exists(dotGit) || File.Exists(dotGit))
            return;
        if (File.Exists(repository))
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                $"Runner repository {repository} is a file, not a checkout; it was left untouched.", 409);
        if (Directory.Exists(repository)
            && Filesystem("inspect the runner repository", () => Directory.EnumerateFileSystemEntries(repository).Any()))
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                $"Runner repository {repository} is not empty and has no .git; it was left untouched.", 409);

        var parent = Path.GetDirectoryName(Path.GetFullPath(repository))
            ?? throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                $"Runner repository {repository} has no parent directory to clone from.", 409);
        Filesystem("create the runner repository parent", () => Directory.CreateDirectory(parent));

        var clone = await GitAsync(parent, ct, "clone", "--filter=blob:none", "--no-checkout", cloneSource, repository);
        if (clone.ExitCode != 0)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                "Runner repository clone failed: " + Tail(clone.Stderr), 409);
    }

    public async Task<PhoneHomeWorkspaceRemoveResponse> RemoveAsync(
        PhoneHomeWorkspaceRemoveRequest request, CancellationToken ct)
    {
        var path = request.Path ?? "";
        if (!IsUnderRoot(path))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Only a mirror under the worktree root may be removed.", 409);
        // CARD-0824 S1 §3.6: a slot directory is the pool's, never a legacy removal's, whatever the flag.
        if (RunnerWorkspaceSlotPool.IsSlotLeaf(Path.GetFileName(path.Replace('\\', '/').TrimEnd('/')))
            || SlotPool?.SlotByPath(path) is not null)
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget, WorkspaceSlotCodes.SlotManaged, 409);
        await using var workspace = WorkspaceUseGate is null ? null :
            await WorkspaceUseGate.AcquireRemovalAsync(path, _worktreeRoot, ct);
        if (!Directory.Exists(path))
        {
            await PruneRepositoriesAsync(ct);
            return new PhoneHomeWorkspaceRemoveResponse(true, null);
        }

        if (!request.Force)
        {
            // A dirty mirror is residue the operator must see, not something to delete: the work
            // in it was never pushed, so removing it destroys the only copy.
            var status = await GitAsync(path, ct, "status", "--porcelain");
            if (status.ExitCode != 0)
                return new PhoneHomeWorkspaceRemoveResponse(false, path + " (status unavailable)");
            if (status.Stdout.Trim().Length > 0)
                throw new PhoneHomeAdmissionException(
                    PhoneHomeProblemTypes.UnsupportedTarget, "Mirror has uncommitted changes.", 409);
            if (request.PublishedSha is { } published)
            {
                if (!ShaPattern.IsMatch(published))
                    throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                        "Published sha must be 40 lowercase hex characters.", 409);
                var tip = await GitAsync(path, ct, "rev-parse", "HEAD");
                if (tip.ExitCode != 0 || !ShaPattern.IsMatch(tip.Stdout.Trim()))
                    throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnpublishedWork,
                        $"Mirror {path} tip could not be checked against published {published}.", 409);
                var ancestor = await GitAsync(path, ct, "merge-base", "--is-ancestor", tip.Stdout.Trim(), published);
                if (ancestor.ExitCode != 0)
                    throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnpublishedWork,
                        $"Mirror {path} has unpublished tip {tip.Stdout.Trim()} (published {published}).", 409);
            }
        }

        var repository = await OwningRepositoryAsync(path, ct);
        var remove = await GitAsync(repository, ct, "worktree", "remove", "--force", path);
        if (remove.ExitCode != 0 && Directory.Exists(path))
            return new PhoneHomeWorkspaceRemoveResponse(false, path);
        await GitAsync(repository, ct, "worktree", "prune");
        return new PhoneHomeWorkspaceRemoveResponse(!Directory.Exists(path), Directory.Exists(path) ? path : null);
    }

    /// <summary>Publish only this mirror's own branch when its tip fast-forwards the dispatch base.</summary>
    public async Task<PhoneHomeWorkspacePublishResponse> PublishAsync(
        PhoneHomeWorkspacePublishRequest request, CancellationToken ct)
    {
        // CARD-1817. The whole publish is the land, including the reads before the push.
        using var land = Activity?.EnterWorktreeOrLand();
        var path = request.Path ?? "";
        var name = Path.GetFileName(path.TrimEnd('/', '\\'));
        // CARD-0824 S1: a slot leaf is admitted only for its current lessee's own branch (by ledger).
        var slot = RunnerWorkspaceSlotPool.IsSlotLeaf(name) ? SlotPool?.SlotByPath(path) : null;
        var owner = slot is { State: WorkspaceSlotStates.Leased, ReleaseRequested: false, TaskId: { } lessee }
            && string.Equals(slot.Branch, request.Branch, StringComparison.Ordinal)
            ? lessee.ToString("N")[..8]
            : NamePattern.IsMatch(name) ? name[5..] : null;
        if (!IsUnderRoot(path) || owner is null
            || (!DelegateBranchName.TryParse(request.Branch, out var parsed) || parsed.Branch != request.Branch || parsed.ShortId != owner)
            || !ShaPattern.IsMatch(request.BaselineSha ?? "")
            || (request.RemoteSha is not null && !ShaPattern.IsMatch(request.RemoteSha)))
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                "Publish target must be this task's mirror, branch and full commit ids.", 409);
        var resolved = TryResolveFinal(path);
        var root = TryResolveFinal(_worktreeRoot);
        if (resolved is null || root is null || !IsInside(resolved, root)
            || !string.Equals(Path.GetDirectoryName(resolved), root, StringComparison.Ordinal)
            || !Directory.Exists(resolved))
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                "Publish target is not a runner mirror.", 409);
        var repository = await OwningRepositoryAsync(path, ct);
        var symbolic = await GitAsync(path, ct, "symbolic-ref", "-q", "HEAD");
        var onBranch = symbolic.ExitCode == 0 && symbolic.Stdout.Trim() == "refs/heads/" + request.Branch;
        var gitDir = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-dir");
        if (gitDir.ExitCode != 0)
            return new(null, "unknown", null, false, false, "inspection_unavailable");
        var directory = gitDir.Stdout.Trim();
        var rebase = new[] { "rebase-merge", "rebase-apply" }
            .Select(name => Path.Combine(directory, name)).FirstOrDefault(Directory.Exists);
        var sequencer = rebase is not null || Directory.Exists(Path.Combine(directory, "sequencer"))
            || File.Exists(Path.Combine(directory, "MERGE_HEAD"))
            || File.Exists(Path.Combine(directory, "CHERRY_PICK_HEAD"))
            || File.Exists(Path.Combine(directory, "REVERT_HEAD"));

        var head = await GitAsync(path, ct, "rev-parse", "HEAD");
        var status = await GitAsync(path, ct, "status", "--porcelain");
        if (head.ExitCode != 0 || !ShaPattern.IsMatch(head.Stdout.Trim()) || status.ExitCode != 0)
            return new(null, "unknown", null, false, false, "inspection_unavailable");
        var tip = head.Stdout.Trim();
        var dirty = status.Stdout.Length > 0;
        if (sequencer || !onBranch)
            return await InspectUnpublishedAsync(repository, request, new(tip, "unknown", null, dirty, false,
                sequencer ? "sequencer_active" : "not_on_branch"), onBranch, rebase, ct);

        var baseAncestor = await GitAsync(path, ct, "merge-base", "--is-ancestor", request.BaselineSha, tip);
        bool? descendsFromBaseline = baseAncestor.ExitCode switch { 0 => true, 1 => false, _ => null };
        var remote = request.RemoteSha ?? request.BaselineSha;
        string relation;
        if (tip == remote) relation = "equal";
        else if (descendsFromBaseline == false) relation = "diverged";
        else
        {
            var forward = await GitAsync(path, ct, "merge-base", "--is-ancestor", remote!, tip);
            if (forward.ExitCode == 0) relation = "descends";
            else if (forward.ExitCode != 1) relation = "unknown";
            else
            {
                var reverse = await GitAsync(path, ct, "merge-base", "--is-ancestor", tip, remote!);
                relation = reverse.ExitCode switch { 0 => "behind", 1 => "diverged", _ => "unknown" };
            }
        }
        if (relation == "equal")
            return new(tip, relation, descendsFromBaseline, dirty, false, null);
        if (!request.Publish || dirty || relation != "descends")
            return await InspectUnpublishedAsync(repository, request,
                new(tip, relation, descendsFromBaseline, dirty, false, null), onBranch, rebase, ct);
        using var pushBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pushBudget.CancelAfter(TimeSpan.FromSeconds(60));
        (int ExitCode, string Stdout, string Stderr) push;
        try
        {
            push = await GitAsync(path, pushBudget.Token, "push", "origin",
                "refs/heads/" + request.Branch + ":refs/heads/" + request.Branch);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(tip, relation, descendsFromBaseline, dirty, false, "push_rejected");
        }
        // Git stderr can contain a credential-bearing remote URL; keep only a stable refusal.
        return push.ExitCode == 0
            ? new(tip, relation, descendsFromBaseline, dirty, true, null)
            : await InspectUnpublishedAsync(repository, request,
                new(tip, relation, descendsFromBaseline, dirty, false, "push_rejected"), onBranch, rebase, ct);
    }

    // CARD-0837. The usual attached, equal tip is already proved by the server's exact ref
    // observation. Only an exceptional mirror needs the other origin heads. Publication by
    // patch is reporting evidence only and never authorizes deletion of a slot's history.
    private async Task<PhoneHomeWorkspacePublishResponse> InspectUnpublishedAsync(
        string repository, PhoneHomeWorkspacePublishRequest request, PhoneHomeWorkspacePublishResponse result,
        bool onBranch, string? rebase, CancellationToken ct)
    {
        var path = request.Path;
        var unavailable = result with { Refusal = "inspection_unavailable" };
        var tips = new HashSet<string>(StringComparer.Ordinal) { result.Tip! };
        if (!onBranch)
        {
            var branch = await GitAsync(path, ct, "rev-parse", "--verify", "--quiet", "refs/heads/" + request.Branch);
            if (branch.ExitCode == 0) tips.Add(branch.Stdout.Trim());
            else if (branch.ExitCode != 1) return unavailable;
        }
        if (rebase is not null)
        {
            // HEAD can already be on the new base. The pre-rebase tip and the commit
            // stopped on a conflict still belong to this worktree, even for a detached rebase.
            var original = Path.Combine(rebase, "orig-head");
            if (File.Exists(original)) tips.Add((await File.ReadAllTextAsync(original, ct)).Trim());
            var stopped = Path.Combine(Path.GetDirectoryName(rebase)!, "REBASE_HEAD");
            if (File.Exists(stopped)) tips.Add((await File.ReadAllTextAsync(stopped, ct)).Trim());
        }
        if (tips.Any(sha => !ShaPattern.IsMatch(sha))) return unavailable;

        var fetch = await GitAsync(path, ct, "fetch", "--atomic", "--prune", "--no-tags", "--no-write-fetch-head",
            "origin", "+refs/heads/*:refs/remotes/origin/*");
        if (fetch.ExitCode != 0) return unavailable;
        var local = await AuditHistoryAsync(repository, path, ["--no-replace-objects", "log", "--format=%H %s",
            .. tips, "--not", "--remotes=origin", "--"], null, ct);
        if (local.Output is null) return local.Missing is null ? unavailable : result with { Refusal = local.Missing };
        var commits = local.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var bySha = result with { UnpublishedCommits = commits };
        if (commits.Length == 0) return bySha;

        // One patch comparison across all heads. The symmetric ranges put our tips on
        // the left and exclude their shared base. Merge commits still require an exact SHA.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(20), PatchClock);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct, budget.Token);
        try
        {
            var patches = await GitAsync(path, deadline.Token, ["--no-replace-objects", "rev-list", "--left-only",
                "--cherry-mark", "--remotes=origin", .. tips.Select(t => t + "..." + request.BaselineSha), "--"]);
            if (patches.ExitCode != 0) return bySha;
            var equivalent = patches.Stdout.Split('\n').Where(line => line.StartsWith('='))
                .Select(line => line[1..].TrimEnd()).ToHashSet(StringComparer.Ordinal);
            return result with { UnpublishedCommits = commits.Where(line => !equivalent.Contains(line[..40])).ToArray() };
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is OperationCanceledException or PhoneHomeAdmissionException or IOException)
        {
            return bySha;
        }
    }

    internal async Task<string> OwningRepositoryAsync(string path, CancellationToken ct)
    {
        var common = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
        if (common.ExitCode == 0 && IsOwnedCommonDirectory(common.Stdout.Trim()))
            return Path.GetDirectoryName(common.Stdout.Trim())!;
        throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
            $"Mirror {path} does not belong to a runner repository.", 409);
    }

    internal bool IsOwnedCommonDirectory(string common)
    {
        var directory = Path.GetDirectoryName(common);
        return directory is not null && Path.GetFileName(common) == ".git"
            && (PathsEqual(directory, _repository)
                || (PathsEqual(Path.GetDirectoryName(directory) ?? "", _policy.RepositoriesRoot)
                    && Directory.Exists(Path.Combine(directory, ".git"))));
    }

    private async Task PruneRepositoriesAsync(CancellationToken ct)
    {
        // RemoveAsync holds the optional shared admission through this repository-wide prune.
        // Do not acquire it again here: the present-path branch uses the same outer lease.
        var repositories = new List<string> { _repository };
        try
        {
            if (Directory.Exists(_policy.RepositoriesRoot))
                repositories.AddRange(Directory.EnumerateDirectories(_policy.RepositoriesRoot)
                    .Where(path => Directory.Exists(Path.Combine(path, ".git"))));
        }
        catch (IOException) { /* The mirror is already absent; pruning is best effort. */ }
        catch (UnauthorizedAccessException) { /* Same: do not invent residue. */ }
        foreach (var repository in repositories.Distinct(StringComparer.Ordinal))
        {
            if (Directory.Exists(Path.Combine(repository, ".git")))
            {
                try { await GitAsync(repository, ct, "worktree", "prune"); }
                catch (PhoneHomeAdmissionException) { /* Continue other checkouts. */ }
            }
        }
    }

    /// <summary>
    /// CARD-0604 G-21. Writes a spilled body the Input operation carried, inside the session's own
    /// runner cwd. The relative path is the dispatcher's own and is still bounded here: the runner
    /// never writes outside the directory it was told to write in.
    /// </summary>
    public async Task WriteSpillAsync(string runnerCwd, PhoneHomeInputSpill spill, CancellationToken ct)
    {
        if (!IsUnderRoot(runnerCwd) && runnerCwd.TrimEnd('/') != Path.GetDirectoryName(_worktreeRoot)?.Replace('\\', '/'))
        {
            // The workspace root itself is admitted (a named agent's cwd); anything else must be
            // a mirror under the worktree root.
            var root = Path.GetDirectoryName(_worktreeRoot)?.Replace('\\', '/') ?? "";
            if (runnerCwd.TrimEnd('/') != root)
                throw new PhoneHomeAdmissionException(
                    PhoneHomeProblemTypes.UnsupportedTarget, "Spill target is outside the runner workspace.", 409);
        }

        var relative = (spill.RelativePath ?? "").Replace('\\', '/');
        if (spill.MessageId is { } messageId
            && !string.Equals(relative, $".antiphon/inbox/{messageId:D}.md", StringComparison.Ordinal))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Spill path does not match its queue identity.", 409);
        // An ABSOLUTE path is refused rather than quietly rebased under the cwd: "/etc/passwd"
        // silently becoming "<mirror>/etc/passwd" would be safe but is not what the caller asked
        // for, and a spill pointer the agent is told to read must name the file that exists.
        if (relative.Length == 0
            || relative[0] == '/'
            || (relative.Length > 1 && relative[1] == ':')
            || relative.Split('/').Any(segment => segment is "" or "." or ".."))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Spill relative path is not admitted.", 409);

        // Lexical admission above does not see a symlink. The bytes have to land inside the
        // resolved mirror, or a directory link planted in that mirror writes somewhere else.
        var mirror = TryResolveFinal(runnerCwd);
        if (mirror is null || !ResolvedMirrorIsAdmitted(mirror)
            || !TryResolveContained(mirror, relative, out var full))
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "Spill path escapes the mirror worktree.", 409);

        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(full, spill.Body ?? "", new UTF8Encoding(false), ct);
    }

    private bool ResolvedMirrorIsAdmitted(string resolvedMirror)
    {
        var worktrees = TryResolveFinal(_worktreeRoot) ?? Path.GetFullPath(_worktreeRoot);
        if (IsInside(resolvedMirror, worktrees))
        {
            var rest = Path.GetRelativePath(worktrees, resolvedMirror);
            return rest.Length > 0
                && rest is not "."
                && !rest.Contains(Path.DirectorySeparatorChar)
                && !rest.Contains(Path.AltDirectorySeparatorChar);
        }

        var parent = Path.GetDirectoryName(_worktreeRoot);
        if (string.IsNullOrEmpty(parent))
            return false;
        var resolvedParent = TryResolveFinal(parent) ?? Path.GetFullPath(parent);
        return PathsEqual(resolvedMirror, resolvedParent);
    }

    private static bool TryResolveContained(string mirrorRoot, string relative, out string full)
    {
        var current = mirrorRoot;
        var parts = relative.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var next = Path.Combine(current, parts[i]);
            // Exists follows a link and is false when the target is missing, so a dangling
            // symlink looks like a new file. LinkTarget sees the link itself. Writing through
            // it would create the target outside this mirror.
            if (IsSymbolicLink(next) || Directory.Exists(next) || File.Exists(next))
            {
                next = TryResolveFinal(next) ?? "";
                if (next.Length == 0 || !IsInside(next, mirrorRoot))
                {
                    full = "";
                    return false;
                }
            }
            else
            {
                next = Path.GetFullPath(next);
                if (!IsInside(next, mirrorRoot))
                {
                    full = "";
                    return false;
                }
            }

            if (i == parts.Length - 1)
            {
                full = next;
                return true;
            }

            current = next;
        }

        full = "";
        return false;
    }

    /// <summary>Follow directory and file links. Null when a link cannot be resolved (moved to <see cref="RunnerWorkspacePaths"/>, Herdr extraction slice 8).</summary>
    internal static string? TryResolveFinal(string path) => RunnerWorkspacePaths.TryResolveFinal(path);

    /// <summary><see cref="RunnerWorkspacePaths.TryResolveFinal(string, Func{FileSystemInfo, FileSystemInfo?})"/>.</summary>
    internal static string? TryResolveFinal(string path, Func<FileSystemInfo, FileSystemInfo?> resolveFinal) =>
        RunnerWorkspacePaths.TryResolveFinal(path, resolveFinal);

    private static bool IsSymbolicLink(string path) => RunnerWorkspacePaths.IsSymbolicLink(path);

    internal static bool IsInside(string candidate, string root)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var prefix = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(candidate).StartsWith(prefix, comparison);
    }

    internal static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
            comparison);
    }

    internal bool IsUnderRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        var normalized = path.Replace('\\', '/').TrimEnd('/');
        var prefix = _worktreeRoot + "/";
        if (!normalized.StartsWith(prefix, StringComparison.Ordinal))
            return false;
        var rest = normalized[prefix.Length..];
        return rest.Length > 0 && !rest.Contains('/', StringComparison.Ordinal) && rest is not ("." or "..");
    }

    internal Task<(int ExitCode, string Stdout, string Stderr)> GitAsync(
        string workingDirectory, CancellationToken ct, params string[] args)
        => GitAsync(workingDirectory, ct, strictPathOutput: false, args);

    internal async Task<(int ExitCode, string Stdout, string Stderr)> GitAsync(
        string workingDirectory, CancellationToken ct, bool strictPathOutput, params string[] args)
    {
        // Held for the whole call, including an in-process read: that is still this task's git call.
        using var git = Activity?.EnterGit();
        using var add = args is ["worktree", "add", ..] ? Activity?.EnterWorktreeOrLand() : null;
        GitCallForTest?.Invoke(args);
        // The wrapper makes this an external Git read even if an in-process status reader is available.
        Func<ProcessStartInfo, Process?> start = strictPathOutput ? StartPathRead : _startProcess;
        return await RunGitCoreAsync(workingDirectory, start, _timeout, ct, args, inspection: false,
            extraEnvironment: GitEnvironmentForTest);
    }

    private Process? StartPathRead(ProcessStartInfo start)
    {
        start.StandardOutputEncoding = GitPathEncoding;
        return _startProcess(start);
    }

    internal Task<(int ExitCode, string Stdout, string Stderr)> InspectionGitAsync(
        string workingDirectory, CancellationToken ct, params string[] args)
    {
        GitCallForTest?.Invoke(args);
        return RunGitCoreAsync(workingDirectory, _startProcess, _timeout, ct, args, inspection: true,
            extraEnvironment: GitEnvironmentForTest);
    }

    internal static Task<(int ExitCode, string Stdout, string Stderr)> RunGitAsync(
        string workingDirectory, Func<ProcessStartInfo, Process?> startProcess, TimeSpan budget,
        CancellationToken ct, params string[] args) =>
        RunGitCoreAsync(workingDirectory, startProcess, budget, ct, args, inspection: false);

    /// <summary><see cref="InspectionGitAsync"/> without a service: the isolated inspection child, or its in-process answer.</summary>
    internal static Task<(int ExitCode, string Stdout, string Stderr)> RunInspectionGitAsync(
        string workingDirectory, Func<ProcessStartInfo, Process?> startProcess, TimeSpan budget,
        CancellationToken ct, params string[] args) =>
        RunGitCoreAsync(workingDirectory, startProcess, budget, ct, args, inspection: true);

    /// <summary>
    /// A test process starter (pass its start method as the delegate) that still lets reads be answered in process:
    /// it says per command whether one may be (not when it scripts a fault for it), and is told about each one that
    /// was, so it can count it like a started git.
    /// </summary>
    internal interface IInProcessGitStarter
    {
        /// <summary>Whether this read may be answered in process. May set the child's environment on <paramref name="psi"/>.</summary>
        bool MayAnswerInProcess(ProcessStartInfo psi);

        void AnsweredInProcess(ProcessStartInfo psi);
    }

    private static readonly System.Reflection.MethodInfo ProcessStart =
        typeof(Process).GetMethod(nameof(Process.Start), [typeof(ProcessStartInfo)])!;

    /// <summary>
    /// libgit2's answer to a read git would print without writing to stderr (the server's
    /// <c>InProcessGitReads.TryAnswerSilently</c>: rev-parse, symbolic-ref, merge-base --is-ancestor, a status listing,
    /// ls-files -v, ls-remote of a local-path remote, remote get-url judged against this child's environment, cat-file -e (a
    /// present object, or an absent one outside a partial clone: callers read its exit code only), rev-list --count
    /// &lt;a&gt;..&lt;b&gt;), or null
    /// to start git. Only for the real process starter (a test
    /// that injects one to fault, hold or count git still sees every command, unless the starter is an
    /// <see cref="IInProcessGitStarter"/> that allows the read and is told about it) and only where the child would read
    /// the repository libgit2 opens. An inspection run (isolated config, no replace objects, no lazy fetch) may be
    /// answered too: libgit2 runs no configured command, hook, filter or fetch, applies no replace ref (an
    /// <c>Unusual</c> repository, one with replace refs or grafts, goes to git), and every config-dependent answer
    /// (status, ls-files, remote get-url) is judged against the inspection child's own isolated environment.
    /// Its ls-remote (a null git dir) and its writes always start git.
    /// <c>ANTIPHON_GIT_INPROCESS=off</c> turns it off.
    /// </summary>
    private static async Task<(int ExitCode, string Stdout, string Stderr)?> InProcessAnswerAsync(string workingDirectory,
        Func<ProcessStartInfo, Process?> startProcess, ProcessStartInfo psi, string[] args, bool inspection,
        TimeSpan budget, CancellationToken ct)
    {
        if (!Antiphon.GitInProcess.InProcessGitReads.Enabled || args.Length == 0) return null;
        var observer = startProcess.Target as IInProcessGitStarter;
        if (observer is null && (startProcess.Target is not null || startProcess.Method != ProcessStart)) return null;
        // Never for the inspection child: nothing it runs fetches or pushes.
        var fetch = !inspection && (Antiphon.GitInProcess.InProcessGitReads.IsSingleBranchFetch(args)
            || Antiphon.GitInProcess.InProcessGitReads.IsSingleRefPush(args)
            || Antiphon.GitInProcess.InProcessGitReads.IsWorktreeAdd(args));
        if (observer is not null && !observer.MayAnswerInProcess(psi)) return null;
        if (!Antiphon.GitInProcess.InProcessGitReads.ChildReadsSameRepository(psi)) return null;
        if (fetch)
        {
            var fetched = await InProcessFetchAsync(workingDirectory, psi, args, budget, ct);
            if (fetched is not null) observer?.AnsweredInProcess(psi);
            return fetched;
        }
        // A test starter may isolate its children's config (GIT_CONFIG_NOSYSTEM, GIT_CONFIG_GLOBAL): ls-remote's URL
        // rewrites are then git's to read, and the status config is judged against that child's environment. The
        // inspection child's config is isolated the same way.
        // The inspection child's ls-remote runs with a null git dir and no system or global config: nothing rewrites
        // its endpoint, so a local path is listed as given. A test starter's isolated child runs it in the repository,
        // whose own config must then not rewrite it either.
        (int ExitCode, string Stdout, string Stderr)? result;
        if (args[0] == "ls-remote" && (inspection || observer is not null))
            result = Antiphon.GitInProcess.InProcessGitReads.TryAnswerIsolatedLsRemote(args, ChildEnvironmentOf(psi),
                    repository: inspection ? null : workingDirectory) is { } listed
                ? (listed.ExitCode, listed.Output, "") : null;
        else if (inspection && args.Contains("update-ref"))
            return null;
        else
            result = InProcessRead(workingDirectory, psi, args, childEnvironment: observer is not null || inspection);
        if (result is not null) observer?.AnsweredInProcess(psi);
        return result;
    }

    /// <summary>How long a cancelled in-process fetch is waited for before the caller stops waiting.</summary>
    private static readonly TimeSpan CancelledFetchWait = TimeSpan.FromSeconds(5);

    /// <summary>How long a caller past its budget waits for a write that has already committed to finish its last file writes.</summary>
    private static readonly TimeSpan CommittedWriteWait = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A single-branch fetch or single-ref push made by libgit2 on its own thread (<see cref="Antiphon.GitInProcess.InProcessGitReads.TryFetch"/>,
    /// <see cref="Antiphon.GitInProcess.InProcessGitReads.TryPush"/>; a push declines only before its destination is swapped),
    /// under the same budget as the git child it replaces (and git, if it then runs, gets only what is left): a budget
    /// spent is git's "timed out" admission, a caller cancellation is thrown. Only a local-path remote is fetched in
    /// process, which calls its progress callbacks throughout, so a cancelled fetch stops promptly and puts back what
    /// it wrote (tracking ref, FETCH_HEAD); the caller is answered once it has, or after <see cref="CancelledFetchWait"/>
    /// for one that has not (a disk that stopped answering), which is then told to write nothing more. Null when
    /// libgit2 declines or fails, and git runs the fetch; the reason is tagged on the command's span
    /// (<c>git.inprocess.declined</c>).
    /// </summary>
    private static async Task<(int ExitCode, string Stdout, string Stderr)?> InProcessFetchAsync(string workingDirectory,
        ProcessStartInfo psi, string[] args, TimeSpan budget, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);
        var child = ChildEnvironmentOf(psi);
        var token = timeout.Token;
        string? declined = null;
        var abandoned = new Antiphon.GitInProcess.InProcessWriteState();
        var work = Task.Factory.StartNew(() =>
            {
                var result = Antiphon.GitInProcess.InProcessGitReads.IsWorktreeAdd(args)
                    ? Antiphon.GitInProcess.InProcessGitReads.TryAddWorktree(workingDirectory, args, child, token, abandoned)
                    : Antiphon.GitInProcess.InProcessGitReads.IsSingleRefPush(args)
                    ? Antiphon.GitInProcess.InProcessGitReads.TryPush(workingDirectory, args, child, token, abandoned)
                    : Antiphon.GitInProcess.InProcessGitReads.TryFetch(workingDirectory, args, child, token, abandoned);
                declined = Antiphon.GitInProcess.InProcessGitReads.LastFetchDecline;
                return result;
            },
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            var done = await work.WaitAsync(token);
            if (done is null && declined is not null) System.Diagnostics.Activity.Current?.SetTag("git.inprocess.declined", declined);
            return done is { } fetched ? (fetched.ExitCode, fetched.Output, "") : null;
        }
        catch (OperationCanceledException)
        {
            // A cancelled local fetch stops at its next callback and undoes its writes; wait a little for that, then
            // stop waiting (a disk that stopped answering) and tell it to write nothing more.
            try { await work.WaitAsync(CancelledFetchWait, CancellationToken.None); }
            catch (Exception) { /* cancelled, failed or still running */ }
            // Exactly one side wins (InProcessWriteState): a write that has committed is the answer, even one past the
            // budget, so its caller is told it happened rather than that it timed out (a caller's own cancellation
            // still wins); otherwise it is abandoned and makes no further visible change.
            if (!abandoned.TryAbandon())
            {
                // Its last steps are plain file writes; a disk that stops answering, or a failure after the commit
                // (which undoes it), is answered as the timeout below rather than waited on or thrown through.
                try
                {
                    var late = await work.WaitAsync(CommittedWriteWait, ct);
                    if (late is { } done) return (done.ExitCode, done.Output, "");
                }
                catch (Exception) when (!ct.IsCancellationRequested) { /* undone, failed or still finishing */ }
            }
            _ = work.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            System.Diagnostics.Activity.Current?.SetTag("git.spawned", false);
            System.Diagnostics.Activity.Current?.SetTag("git.inprocess.cancelled", true);
            if (ct.IsCancellationRequested) throw;
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "git " + string.Join(' ', args) + " timed out.", 409);
        }
    }

    /// <summary>
    /// The child's environment as the in-process readers judge it. A GIT_CONFIG_GLOBAL or GIT_CONFIG_SYSTEM naming an
    /// existing empty file is the same config as the null device; naming it so lets every child isolated that way (a
    /// test's per-scratch empty file) share one cached config view instead of asking git once per file.
    /// </summary>
    private static Dictionary<string, string?> ChildEnvironmentOf(ProcessStartInfo psi)
    {
        var environment = new Dictionary<string, string?>(psi.Environment,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var name in new[] { "GIT_CONFIG_GLOBAL", "GIT_CONFIG_SYSTEM" })
        {
            if (!environment.TryGetValue(name, out var file) || string.IsNullOrEmpty(file) || !Path.IsPathFullyQualified(file)) continue;
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists || info.Length != 0 || info.LinkTarget is not null) continue;
                // Readable too: git warns about a config file it cannot open.
                using (new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1)) { }
                environment[name] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return environment;
    }

    private static (int ExitCode, string Stdout, string Stderr)? InProcessRead(string workingDirectory,
        ProcessStartInfo psi, string[] args, bool childEnvironment)
    {
        // The slot pool prefixes every command with -c core.longpaths=true. That key only lets git open long work-tree
        // paths: no ref, object or config read depends on it, and libgit2 declines a path it cannot open (git answers).
        // Status and ls-files parse their own -c pairs (and do not judge core.longpaths).
        if (args is ["-c", "core.longpaths=true", var verb, ..] && verb is not ("status" or "ls-files")) args = args[2..];
        // The one write libgit2 makes here: deleting a branch or remote-tracking ref (InProcessGitReads.TryDeleteRef
        // leaves anything with a hook, injected config or an unusual ref to git).
        if (args is ["update-ref", "-d", _])
            return Antiphon.GitInProcess.InProcessGitReads.TryDeleteRef(workingDirectory, args) is { } deleted
                ? (deleted.ExitCode, deleted.Output, "") : null;
        // remote get-url <name> reads config: judged against this child's own environment (only the auto-maintenance
        // keys are appended after this point, and they decide no URL).
        var child = childEnvironment || Antiphon.GitInProcess.InProcessGitReads.IsRemoteGetUrl(args) ? ChildEnvironmentOf(psi) : null;
        return Antiphon.GitInProcess.InProcessGitReads.TryAnswerSilently(workingDirectory, args, child) is { } answer
            ? (answer.ExitCode, answer.Output, "") : null;
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunGitCoreAsync(
        string workingDirectory, Func<ProcessStartInfo, Process?> startProcess, TimeSpan budget,
        CancellationToken ct, string[] args, bool inspection,
        IReadOnlyDictionary<string, string>? extraEnvironment = null, string? standardInput = null)
    {
        // Same shape as the server's ServerGitProcess spans, so traces attribute runner-side git too.
        // Named by the subcommand, after any leading -c key=value pairs (the slot pool's core.longpaths prefix).
        var verb = 0;
        while (verb + 1 < args.Length && args[verb] == "-c") verb += 2;
        var isFetch = verb < args.Length && args[verb] == "fetch";
        using var span = Antiphon.Observability.AntiphonTrace.Span(
            "git " + (verb < args.Length ? args[verb] : ""), "git.runner", inspection ? "session-runner-inspection" : "session-runner");
        span?.SetTag("git.spawned", true);
        // The command's options only (code-supplied flags, never a path, ref or id), so a trace tells read shapes apart.
        span?.SetTag("git.flags", string.Join(' ', args.Skip(verb + 1).Where(arg => arg.StartsWith('-') && !arg.Contains('/') && !arg.Contains('\\'))));
        var psi = new ProcessStartInfo
        {
            FileName = "git",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = standardInput is not null,
            UseShellExecute = false,
        };
        if (extraEnvironment is not null)
        {
            foreach (var pair in extraEnvironment)
                psi.Environment[pair.Key] = pair.Value;
        }
        if (inspection)
        {
            // Read-only eligibility must never execute repository/user-configured commands,
            // consult a redirected index, lazily fetch, or trust replacement ancestry.
            psi.ArgumentList.Add("--no-replace-objects");
            // ls-remote needs no local repository. An explicit null git-dir prevents
            // remote.<name>.vcs, include files and URL rewrites from running helpers.
            if (args[0] == "ls-remote")
                psi.ArgumentList.Add("--git-dir=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"));
            foreach (var key in psi.Environment.Keys.Where(key => key.StartsWith("GIT_CONFIG_KEY_", StringComparison.Ordinal)
                || key.StartsWith("GIT_CONFIG_VALUE_", StringComparison.Ordinal)).ToArray()) psi.Environment.Remove(key);
            foreach (var key in new[] { "GIT_CONFIG_PARAMETERS", "GIT_CONFIG_COUNT", "GIT_CONFIG", "GIT_DIR",
                "GIT_COMMON_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_OBJECT_DIRECTORY",
                "GIT_ALTERNATE_OBJECT_DIRECTORIES", "GIT_NAMESPACE", "GIT_REPLACE_REF_BASE",
                "GIT_EXTERNAL_DIFF", "GIT_SSH", "GIT_SSH_COMMAND", "GIT_PROXY_COMMAND" }) psi.Environment.Remove(key);
            var nullFile = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            psi.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            psi.Environment["GIT_CONFIG_SYSTEM"] = nullFile;
            psi.Environment["GIT_CONFIG_GLOBAL"] = nullFile;
            psi.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
            psi.Environment["GIT_GRAFT_FILE"] = nullFile;
            psi.Environment["GIT_NO_LAZY_FETCH"] = "1";
            var overrides = new (string Key, string Value)[]
            {
                ("core.fsmonitor", "false"), ("core.hooksPath", nullFile), ("core.attributesFile", nullFile),
                ("core.untrackedCache", "false"), ("diff.external", ""), ("credential.helper", ""),
                ("core.sshCommand", "ssh"), ("remote.origin.uploadpack", "git-upload-pack"),
                ("protocol.allow", "never"), ("protocol.file.allow", "always"), ("protocol.ssh.allow", "always"),
                ("protocol.http.allow", "always"), ("protocol.https.allow", "always"),
                ("maintenance.auto", "false"), ("gc.auto", "0"), ("submodule.recurse", "false"),
            };
            psi.Environment["GIT_CONFIG_COUNT"] = overrides.Length.ToString(System.Globalization.CultureInfo.InvariantCulture);
            for (var i = 0; i < overrides.Length; i++)
            {
                psi.Environment["GIT_CONFIG_KEY_" + i] = overrides[i].Key;
                psi.Environment["GIT_CONFIG_VALUE_" + i] = overrides[i].Value;
            }
        }
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        // No interactive credential prompt can ever block this process: the deploy key is the only
        // credential and it is BatchMode.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        if (isFetch) psi.Environment["LC_ALL"] = "C"; // Stable local lock diagnostics.

        var answering = Stopwatch.GetTimestamp();
        if (standardInput is null
            && await InProcessAnswerAsync(workingDirectory, startProcess, psi, args, inspection, budget, ct) is { } answered)
        {
            ct.ThrowIfCancellationRequested();
            span?.SetTag("git.spawned", false);
            return answered;
        }
        // One budget for the command: what an in-process attempt (a libgit2 fetch that failed slowly) spent is not
        // given to git again.
        budget -= Stopwatch.GetElapsedTime(answering);
        if (budget <= TimeSpan.Zero)
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "git " + string.Join(' ', args) + " timed out.", 409);

        if (!inspection)
        {
            // CARD-1441: non-inspection children append the same two keys. Inspection already
            // sets them inside the isolated list above and must not be appended again.
            // CARD-1817: an invalid count is a named refusal, and it is raised only once an
            // in-process read has had its chance. Those reads do not consult the count, except remote get-url,
            // which reads the child's injected keys and itself falls back (runs git) on a count git would refuse.
            try
            {
                RunnerGitProcess.DisableAutoMaintenance(psi);
            }
            catch (InvalidOperationException ex) when (ex.Message == "git_config_count_invalid")
            {
                throw new PhoneHomeAdmissionException("git_config_count_invalid", "git_config_count_invalid", 409);
            }
        }

        // CARD-0631 D-8: a git that cannot start (missing binary, missing or unreadable cwd, access
        // denial, no process at all) is a named workspace admission the server can answer.
        var stage = "git " + args[0];
        Process? started;
        try
        {
            started = startProcess(psi);
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException
                                       or InvalidOperationException)
        {
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                $"{stage} could not start: {Cause(ex)}", 409);
        }
        using var process = started
            ?? throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                $"{stage} could not start: no process was created.", 409);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);
        var stdout = ReferenceEquals(psi.StandardOutputEncoding, GitPathEncoding)
            ? ReadStrictGitOutputAsync(process.StandardOutput.BaseStream, timeout.Token)
            : process.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderr = isFetch ? ReadFetchErrorAsync(process.StandardError, timeout.Token)
            : process.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            // A test starter may substitute a child that does not read its input.
            if (standardInput is not null && process.StartInfo.RedirectStandardInput)
            {
                try
                {
                    await process.StandardInput.WriteAsync(standardInput.AsMemory(), timeout.Token);
                    process.StandardInput.Close();
                }
                catch (IOException)
                {
                    // Git exited before reading all of it. Its exit code and stderr say why.
                }
            }
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            // A fetch may be mid-transaction. Let Git's signal handler unlink its own locks.
            // Bind before checking the child so a recycled pid cannot receive our signal.
            List<(int Pid, LinuxProcessIdentity Identity)>? helpers = null;
            if (OperatingSystem.IsLinux() && isFetch)
            {
                try
                {
                    using var signal = LinuxProcessSignal.Bind(process.Id);
                    var snapshot = RunnerGitProcess.CaptureFetchHelpers(process.Id);
                    if (!process.HasExited)
                    {
                        helpers = snapshot;
                        if (signal?.Terminate() == true)
                            await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or TimeoutException or Win32Exception)
                {
                    // Fall through to the hard stop.
                }
            }
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* already gone */ }
            if (helpers is not null) RunnerGitProcess.StopFetchHelpers(helpers);
            try { await process.WaitForExitAsync(CancellationToken.None); } catch { /* reaped or gone */ }
            try { await Task.WhenAll(stdout, stderr); } catch { /* cancelled with the operation */ }
            var diagnostic = isFetch && stderr.IsCompletedSuccessfully && stderr.Result.Length > 0
                ? " " + RunnerGitProcess.FetchDiagnostic(stderr.Result) : "";
            if (ct.IsCancellationRequested && diagnostic.Length != 0)
                throw new OperationCanceledException("git fetch cancelled." + diagnostic, ct);
            if (ct.IsCancellationRequested)
                throw;
            throw new PhoneHomeAdmissionException(
                PhoneHomeProblemTypes.UnsupportedTarget, "git " + string.Join(' ', args) + " timed out." + diagnostic, 409);
        }

        return (process.ExitCode, await stdout, await stderr);
    }

    // ReadToEndAsync discards everything already read when its token expires.
    private static async Task<string> ReadFetchErrorAsync(StreamReader reader, CancellationToken ct)
    {
        var text = new StringBuilder();
        var buffer = new char[4096];
        try
        {
            while (await reader.ReadAsync(buffer.AsMemory(), ct) is var read && read > 0)
                text.Append(buffer, 0, read);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        return text.ToString();
    }

    private static async Task<string> ReadStrictGitOutputAsync(Stream stdout, CancellationToken ct)
    {
        using var bytes = new MemoryStream();
        await stdout.CopyToAsync(bytes, ct);
        // An invalid filename could otherwise decode to the valid name of a different inode.
        return GitPathEncoding.GetString(bytes.GetBuffer(), 0, checked((int)bytes.Length));
    }

    /// <summary>
    /// CARD-0631 D-8: a filesystem failure while preparing the workspace is an admission naming the
    /// stage, not an escaped fault.
    /// </summary>
    private static T Filesystem<T>(string stage, Func<T> action)
    {
        try
        {
            return action();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new PhoneHomeAdmissionException(PhoneHomeProblemTypes.UnsupportedTarget,
                $"Could not {stage}: {Cause(ex)}", 409);
        }
    }

    // The type always, and a bounded message: never a stack trace, environment or payload.
    private static string Cause(Exception ex)
    {
        const int MaxMessage = 200;
        var message = ex.Message.Replace('\r', ' ').Replace('\n', ' ');
        if (message.Length > MaxMessage)
            message = message[..MaxMessage] + "...";
        return ex.GetType().Name + ": " + message;
    }

    private static string Tail(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n').Where(line => line.Trim().Length > 0).ToList();
        return lines.Count == 0 ? "" : lines[^1];
    }
}
