using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;

namespace Antiphon.Tests.TestHelpers;

/// <summary>
/// CARD-0475 S4: in-memory ILandingGit. Supported command shapes are explicit; unexpected
/// calls throw. No default-success and no fallback to a real git process.
/// </summary>
internal sealed class ControlledLandingGit : ILandingGit, IDisposable
{
    private int _oid;
    private int _pid = 2_000_000_000;
    private int _observations;
    private readonly Dictionary<string, string> _refs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Commit> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _index = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _indexModes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _untracked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _targetFiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _targetIndex = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _targetIndexModes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _targetUntracked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Worktree> _worktrees = new(StringComparer.OrdinalIgnoreCase);
    private string _sourceHead;
    private string _sourceBranch;
    private string _targetHead;
    private string _targetBranch;
    private string _remoteTarget;
    private string _remoteSource;
    private string _endpoint;
    private bool _sourceLocked;
    private bool _sourcePrunable;
    private bool _targetLocked;
    private bool _targetPrunable;
    private bool _sourcePresent = true;
    private bool _targetDetached;
    private int? _existsErrorExit;

    public string Root { get; }
    public string Repository { get; }
    public string Source { get; }
    public string Remote { get; }
    public string CommonDir { get; }
    public string GitDirectory { get; }
    public string SourceGitDirectory { get; }
    public string SourceRef { get; }
    public string TargetRef { get; }
    public Guid TaskId { get; }
    public string SeedSha { get; }
    public string Endpoint => _endpoint;
    public string Fingerprint { get; }
    public List<string[]> Trace { get; } = [];
    public List<string[]> OwnedTrace { get; } = [];

    /// <summary>
    /// Debug 847c35c6 / Review c67d7aff: the retired administrative entry's delete. A test injects the
    /// refusal Windows gives while a scanner holds an entry, which Linux cannot raise.
    /// </summary>
    public Antiphon.Server.Infrastructure.Git.WorktreeRenames AdminDeleteRenames { get; set; }
        = Antiphon.Server.Infrastructure.Git.WorktreeRenames.System;
    /// <summary>CARD-0688: every command with the directory it ran in.</summary>
    public List<(string Directory, string[] Arguments)> Commands { get; } = [];
    /// <summary>CARD-0642 D-8 / CARD-0688: one-round-trip remote source rechecks, and a hook keyed by their ordinal.</summary>
    public int SourceRemoteRechecks { get; private set; }
    public Func<int, Task>? OnSourceRecheck { get; set; }
    public Func<Task>? BeforeInspection { get; set; }
    public int InspectionCalls { get; private set; }
    public Func<int, LandSourceInspection?>? InjectInspection { get; set; }
    public Func<Task>? BeforeCommonDirectory { get; set; }
    public Func<string, IReadOnlyList<string>, Task<LandingGitResult?>>? BeforeCommand { get; set; }
    public Func<string, IReadOnlyList<string>, LandingGitResult, Task>? AfterCommand { get; set; }
    public Func<IReadOnlyList<string>, Task>? BeforeObservedCommand { get; set; }
    public Func<Task>? OnFirstRemoteObservation { get; set; }
    public Func<Task>? OnSecondRemoteObservation { get; set; }
    public Action<LandingDestination, string, LandingRemoteObservation>? AfterObservation { get; set; }
    public Func<Task>? OnAncestorCheck { get; set; }
    public int ShowRefExistsErrorExit { get => _existsErrorExit ?? 0; set => _existsErrorExit = value; }
    public string? OverrideCommonDirectory { get; set; }
    public string? OverrideGitDirectory { get; set; }
    public string? OverrideRegisteredPath { get; set; }
    public bool RejectInspection { get; set; }

    public ControlledLandingGit(string? root = null, Guid? taskId = null)
    {
        Root = root ?? Path.Combine(Path.GetTempPath(), "antiphon-c475-" + Guid.NewGuid().ToString("N"));
        TaskId = taskId ?? Guid.NewGuid();
        Repository = Path.Combine(Root, "canonical");
        Source = Path.Combine(Root, "trees", "source");
        Remote = Path.Combine(Root, "remote.git");
        // CARD-0688 D-12: a non-bare layout, so the main checkout is the parent of the common directory and
        // the HEAD-file scan reads real files: <common>/HEAD and <common>/worktrees/<name>/{HEAD,gitdir}.
        CommonDir = Path.Combine(Repository, ".git");
        GitDirectory = CommonDir;
        SourceGitDirectory = Path.Combine(CommonDir, "worktrees", "source");
        SourceRef = $"refs/heads/feat/card-task-{TaskId:N}";
        TargetRef = "refs/heads/master";
        Directory.CreateDirectory(Repository);
        Directory.CreateDirectory(Source);
        Directory.CreateDirectory(Remote);
        Directory.CreateDirectory(CommonDir);
        Directory.CreateDirectory(SourceGitDirectory);
        Directory.CreateDirectory(Path.Combine(CommonDir, "antiphon"));
        SeedSha = NextOid();
        _sourceHead = SeedSha;
        _targetHead = SeedSha;
        _sourceBranch = SourceRef;
        _targetBranch = TargetRef;
        _remoteTarget = SeedSha;
        _remoteSource = SeedSha;
        _refs[SourceRef] = SeedSha;
        _refs[TargetRef] = SeedSha;
        _endpoint = Remote.Replace('\\', '/');
        Fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_endpoint)));
        File.WriteAllText(Path.Combine(Source, ".git"), "gitdir: " + SourceGitDirectory + "\n");
        File.WriteAllText(Path.Combine(Repository, "keep.txt"), "seed\n");
        File.WriteAllText(Path.Combine(Source, "keep.txt"), "seed\n");
        File.WriteAllText(Path.Combine(Repository, "fixture-owner.txt"), TaskId.ToString("N") + "\n");
        File.WriteAllText(Path.Combine(Source, "fixture-owner.txt"), TaskId.ToString("N") + "\n");
        _files["keep.txt"] = "seed\n";
        _index["keep.txt"] = "seed\n";
        _targetFiles["keep.txt"] = "seed\n";
        _targetIndex["keep.txt"] = "seed\n";
        const string ignore = ".antiphon/\n.claude/\nbin-*/\nobj/\n";
        foreach (var checkout in new[] { Repository, Source }) File.WriteAllText(Path.Combine(checkout, ".gitignore"), ignore);
        _files[".gitignore"] = _index[".gitignore"] = _targetFiles[".gitignore"] = _targetIndex[".gitignore"] = ignore;
        // The ownership sentinel is tracked in the real fixture too. Omitting it from
        // the index makes the late-untracked census correctly refuse this fake tree.
        var owner = TaskId.ToString("N") + "\n";
        _files["fixture-owner.txt"] = _index["fixture-owner.txt"] = owner;
        _targetFiles["fixture-owner.txt"] = _targetIndex["fixture-owner.txt"] = owner;
        _objects[SeedSha] = new Commit(SeedSha, [], IndexTree(Source));
        // Git lists the main worktree first.
        _worktrees[Repository] = new Worktree(Repository, TargetRef, SeedSha);
        _worktrees[Source] = new Worktree(Source, SourceRef, SeedSha);
        WriteHeadFiles();
    }

    /// <summary>CARD-0688: the detached worktrees a <c>worktree add --detach</c> created under <c>trees/land</c>: the land
    /// (build) worktree and its rebase sibling.</summary>
    private readonly List<LandTree> _landTrees = [];

    private sealed class LandTree(string path, string admin, string head)
    {
        public string Path { get; } = path;
        public string Admin { get; } = admin;
        public string Head { get; set; } = head;
    }

    private static bool IsRebasePath(string path) => path.EndsWith(ILandWorkspace.RebasePathFor(""), StringComparison.Ordinal);
    private LandTree? BuildTree => _landTrees.Find(t => !IsRebasePath(t.Path));
    private LandTree? LandAt(string path) => _landTrees.Find(t => PathsEqual(t.Path, path));

    /// <summary>The land (build) worktree, its HEAD and its admin directory.</summary>
    public string? Land => BuildTree?.Path;
    public string? LandHead => BuildTree?.Head;
    public string LandAdmin => Path.Combine(CommonDir, "worktrees", "land");

    /// <summary>The HEAD file the scan reads for the main checkout: <c>ref: ...</c> or a SHA.</summary>
    public string MainCheckoutHead() => File.ReadAllText(Path.Combine(CommonDir, "HEAD")).Trim();

    /// <summary>Keeps the on-disk HEAD files in step with the modelled checkouts (the scan reads files, not this model).</summary>
    private void WriteHeadFiles()
    {
        File.WriteAllText(Path.Combine(CommonDir, "HEAD"), _targetDetached ? _targetHead + "\n" : $"ref: {_targetBranch}\n");
        if (_sourcePresent && _worktrees.ContainsKey(Source))
        {
            Directory.CreateDirectory(SourceGitDirectory);
            File.WriteAllText(Path.Combine(SourceGitDirectory, "HEAD"), _sourceBranch.Length == 0 ? _sourceHead + "\n" : $"ref: {_sourceBranch}\n");
            File.WriteAllText(Path.Combine(SourceGitDirectory, "gitdir"), Path.Combine(Source, ".git") + "\n");
        }
        foreach (var tree in _landTrees)
        {
            Directory.CreateDirectory(tree.Admin);
            File.WriteAllText(Path.Combine(tree.Admin, "HEAD"), tree.Head + "\n");
            File.WriteAllText(Path.Combine(tree.Admin, "gitdir"), Path.Combine(tree.Path, ".git") + "\n");
        }
    }

    /// <summary>Detach the main checkout (the target is then checked out nowhere and advances by update-ref).</summary>
    public void DetachTarget()
    {
        _targetDetached = true;
        _worktrees[Repository] = _worktrees[Repository] with { Branch = "" };
        WriteHeadFiles();
    }

    public string SourceHead => _sourceHead;
    public string TargetHead => _targetHead;
    /// <summary>The published branch as anybody else would fetch it; asking for it after it was deleted fails.</summary>
    public string RemoteTarget => RemoteTargetMissing
        ? throw new InvalidOperationException("the target branch no longer exists on the remote") : _remoteTarget;
    public string RemoteSource => _remoteSource;
    public bool RemoteSourceMissing { get; set; }
    public bool RemoteTargetMissing { get; set; }
    public string? SourceReadError { get; set; }
    public int SourceObservationAttempts { get; private set; }
    public Func<int, Task>? OnSourceObservation { get; set; }

    public void SetShowRefExistsError(int exit) => _existsErrorExit = exit;

    public async Task<string> RequiredAsync(string path, params string[] arguments)
    {
        var result = await RunAsync(path, arguments, CancellationToken.None);
        if (!result.Succeeded) throw new InvalidOperationException($"fixture_git_failed:{arguments[0]}:{result.ExitCode}");
        return result.Output;
    }

    public Task AssertRemoteSourceAsync()
    {
        if (RemoteSourceMissing) throw new InvalidOperationException("the published source branch no longer exists on the remote");
        _remoteSource.ShouldRetain(SeedSha);
        return Task.CompletedTask;
    }

    public Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        => ExecuteAsync(repository, arguments, null, ct);

    public async Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments,
        Func<int, long, CancellationToken, Task> started, CancellationToken ct)
        => await ExecuteAsync(repository, arguments, started, ct);

    // Production drops the registration with plain file I/O; modelled as a command so hooks see it.
    public Task<LandingGitResult> UnregisterWorktreeAsync(string repository, string worktreePath, string gitDirectory,
        CancellationToken ct) => ExecuteAsync(repository, ["worktree", "remove", "--registration-only", worktreePath], null, ct);

    public bool? ProcessAlive { get; set; } = false;
    public (int Pid, long StartTicks, bool? Alive)? JournalChild { get; set; }

    public Task<bool?> IsJournalChildAliveAsync(int processId, long startTicks, string? kernelIdentity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(kernelIdentity is null && JournalChild is { } child
            && child.Pid == processId && child.StartTicks == startTicks ? child.Alive : null);
    }

    public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(ProcessAlive);
    }

    public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Resolving a path asks the disk, not Git, so it is the product's own answer.
        return Task.FromResult(Antiphon.Server.Infrastructure.Git.LandingGit.Canonicalize(path));
    }

    public async Task<string> CommonDirectoryAsync(string repository, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (BeforeCommonDirectory is not null) await BeforeCommonDirectory();
        var full = Path.GetFullPath(repository);
        if (PathsEqual(full, Remote)) return Path.GetFullPath(Remote);
        // Git looks upwards for its repository. A directory outside this one's checkouts belongs to another clone.
        for (var directory = full; directory is not null; directory = Path.GetDirectoryName(directory))
            if (IsCheckout(directory)) return Path.GetFullPath(CommonDir);
        return Path.Combine(full, ".git");
    }

    public Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(HasSequencer(LandAt(repository)?.Admin ?? (IsSource(repository) ? SourceGitDirectory : GitDirectory)));
    }

    // An unfinished merge, rebase or cherry-pick is a file in the Git directory, so it is the product's own look at the disk.
    private static bool HasSequencer(string gitDirectory) => Antiphon.Server.Infrastructure.Git.LandingGit.HasSequencerAt(gitDirectory);

    public async Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct)
    {
        string[] list = ["worktree", "list", "--porcelain", "-z"];
        var result = await RunAsync(repository, list, ct);
        if (!result.Succeeded)
            throw new LandingGitCommandException(LandCommandDiagnostic.CommandTemplate(list), result.ExitCode, $"git_exit_{result.ExitCode}");
        return Antiphon.Server.Infrastructure.Git.LandingGit.ParseRegistrations(result.Output);
    }

    /// <summary>CARD-0642: each scoped inspection with the trace length when it was asked for.</summary>
    public List<(LandInspectionScope Scope, int TraceIndex)> InspectionScopes { get; } = [];

    public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, LandInspectionScope scope, CancellationToken ct)
    {
        InspectionScopes.Add((scope, Trace.Count));
        return InspectAsync(coordinates, scope, reviewedSha: null);
    }

    public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, CancellationToken ct) =>
        InspectAsync(coordinates, LandInspectionScope.Full, reviewedSha: null);

    public Task<LandSourceInspection> InspectReviewedSourceAsync(LandSourceCoordinates coordinates, string reviewedSha, CancellationToken ct)
    {
        InspectionScopes.Add((LandInspectionScope.IdentityAndStatus, Trace.Count));
        return InspectAsync(coordinates, LandInspectionScope.IdentityAndStatus, reviewedSha);
    }

    /// <summary>
    /// The decision for a checkout whose branch moved and whose files did not. What real Git needs to judge file contents
    /// (attributes, filters, line endings, modes, nested repositories) belongs to LandRecoveryCheckoutTests on real Git.
    /// </summary>
    public async Task<LandRecoveryCheckoutInspection> InspectRecoveryCheckoutAsync(LandSourceCoordinates coordinates,
        string oldSha, string expectedSha, CancellationToken ct)
    {
        var identity = await InspectAsync(coordinates, LandInspectionScope.IdentityOnly, reviewedSha: null);
        if (!identity.Accepted || identity.Snapshot!.HeadSha != expectedSha)
            return LandRecoveryCheckoutInspection.Refused("adopt_local_changed");
        if (!_objects.TryGetValue(oldSha, out var old) || !_objects.TryGetValue(expectedSha, out var expected))
            return LandRecoveryCheckoutInspection.Refused();
        var index = IndexTree(Source);
        var untouched = index.Count == old.Tree.Count
            && old.Tree.All(file => index.GetValueOrDefault(file.Key) == file.Value
                && File.Exists(Path.Combine(Source, file.Key)) && File.ReadAllText(Path.Combine(Source, file.Key)) == file.Value.Content)
            && CheckoutFiles(Source).All(path => IsIgnored(path) ? !expected.Tree.ContainsKey(path) : old.Tree.ContainsKey(path));
        return untouched ? new(true) : LandRecoveryCheckoutInspection.Refused("source_dirty");
    }

    private static IEnumerable<string> CheckoutFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
            .Where(path => path != ".git" && !path.StartsWith(".git/", StringComparison.OrdinalIgnoreCase));

    private async Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, LandInspectionScope scope, string? reviewedSha)
    {
        InspectionCalls++;
        if (BeforeInspection is not null) await BeforeInspection();
        if (InjectInspection?.Invoke(InspectionCalls) is { } injected) return injected;
        if (coordinates.SourceFullRef == coordinates.TargetFullRef)
            return new(null, "source_equals_target");
        if (!PathsEqual(coordinates.RepositoryPath, Repository))
            return new(null, "wrong_repository");
        if (!PathsEqual(coordinates.WorktreePath, Source) || !_sourcePresent)
            return new(null, "registration_mismatch");
        if (_sourceLocked || _sourcePrunable) return new(null, "registration_unavailable");
        if (_sourceBranch.Length == 0 && _sourceHead != reviewedSha) return new(null, "detached_head");
        if (_sourceBranch.Length == 0 && _worktrees.Values.Any(w => w.Branch == coordinates.SourceFullRef)) return new(null, "source_checked_out");
        if (_sourceBranch.Length != 0 && _sourceBranch != coordinates.SourceFullRef) return new(null, "source_branch_mismatch");
        if (_sourceBranch.Length == 0 && _refs.GetValueOrDefault(coordinates.SourceFullRef) is var tip && tip != _sourceHead)
            return new(null, tip is null ? "source_ref_missing" : "source_changed");
        if (HasSequencer(SourceGitDirectory)) return new(null, "active_sequencer");
        var status = scope == LandInspectionScope.IdentityOnly ? "" : StatusOutput(source: true);
        if (status.Length != 0) return new(null, "source_dirty");
        ImmutableArray<string> ignored = scope == LandInspectionScope.Full ? IgnoredPaths() : [];
        var snapshot = new LandSourceSnapshot(coordinates,
            Path.GetFullPath(OverrideCommonDirectory ?? CommonDir),
            Path.GetFullPath(OverrideRegisteredPath ?? Source),
            Path.GetFullPath(OverrideGitDirectory ?? SourceGitDirectory),
            _sourceBranch, _sourceHead, _sourceHead, status, ignored);
        return new(snapshot, RejectInspection ? "source_rejected" : null);
    }

    public Task<LandingIndexLockObservation> InspectIndexLockAsync(string checkout, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Git finds the lock through the worktree's .git file; without one this is no checkout.
        var link = new FileInfo(Path.Combine(Source, ".git"));
        if (IsSource(checkout) && (!link.Exists || link.Length == 0 || !Directory.Exists(SourceGitDirectory)))
            return Task.FromResult(new LandingIndexLockObservation("", false, null, null, [], GitIndexLock.PathErrorReason));
        var gitDir = IsSource(checkout) ? SourceGitDirectory : LandAt(checkout) is { } tree ? tree.Admin : GitDirectory;
        var path = Path.Combine(gitDir, "index.lock");
        // No git process of the host has anything to do with this model, so none is a candidate holder.
        var observed = GitIndexLock.Observe(path, DateTime.UtcNow, []);
        return Task.FromResult(new LandingIndexLockObservation(
            observed.Path, observed.Present, observed.LastWriteUtc, observed.Length,
            observed.CandidateHolders, null));
    }

    public Task<LandingDestination> DestinationAsync(string repository, string targetFullRef, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (targetFullRef != TargetRef) throw new ArgumentException("invalid_branch");
        return Task.FromResult(new LandingDestination("origin", TargetRef, Fingerprint));
    }

    public async Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination,
        string sourceSha, string observationRef, CancellationToken ct)
    {
        _observations++;
        if (_observations == 1 && OnFirstRemoteObservation is not null) await OnFirstRemoteObservation();
        if (_observations == 2 && OnSecondRemoteObservation is not null) await OnSecondRemoteObservation();
        var read = await RunAsync(repository, ["ls-remote", "--refs", "--exit-code", _endpoint, destination.FullRef], ct);
        if (!read.Succeeded) return Judged(new(null, false, "remote_read_failed"));
        var fetch = await RunAsync(repository,
            ["fetch", "--no-tags", "--no-write-fetch-head", _endpoint, $"{destination.FullRef}:{observationRef}/{Guid.NewGuid():N}"], ct);
        if (!fetch.Succeeded) return Judged(new(null, false, "remote_fetch_failed"));
        var observed = _remoteTarget;
        var ancestry = await RunAsync(repository, ["merge-base", "--is-ancestor", sourceSha, observed], ct);
        return Judged(ancestry.ExitCode switch
        {
            0 => new(observed, true, null),
            1 => new(observed, false, null),
            _ => new LandingRemoteObservation(null, false, "remote_ancestry_error"),
        });

        LandingRemoteObservation Judged(LandingRemoteObservation result)
        {
            AfterObservation?.Invoke(destination, sourceSha, result);
            return result;
        }
    }

    public async Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef,
        string observationPrefix, CancellationToken ct)
    {
        SourceObservationAttempts++;
        if (OnSourceObservation is not null) await OnSourceObservation(SourceObservationAttempts);
        if (SourceReadError is not null) return new(null, null, CurrentFingerprint(), SourceReadError);
        if (RemoteSourceMissing) return new(null, null, CurrentFingerprint(), "source_remote_missing");
        var pin = $"{observationPrefix}/{Guid.NewGuid():N}";
        var fetch = await RunAsync(repository,
            ["fetch", "--no-tags", "--no-write-fetch-head", _endpoint, $"{sourceFullRef}:{pin}"], ct);
        if (!fetch.Succeeded) return new(null, null, CurrentFingerprint(), "source_remote_fetch_failed");
        return new(_remoteSource, pin, CurrentFingerprint(), null);
    }

    public async Task<LandingSourceRecheck> RecheckSourceRemoteAsync(string repository, string sourceFullRef, string expectedSha,
        string expectedFingerprint, CancellationToken ct)
    {
        SourceRemoteRechecks++;
        if (OnSourceRecheck is not null) await OnSourceRecheck(SourceRemoteRechecks);
        var fingerprint = CurrentFingerprint();
        if (fingerprint != expectedFingerprint) return new(null, fingerprint, "source_remote_endpoint_changed");
        var read = await RunAsync(repository, ["ls-remote", "--refs", "--exit-code", _endpoint, sourceFullRef], ct);
        if (read.ExitCode == 2) return new(null, fingerprint, "source_remote_missing");
        if (!read.Succeeded) return new(null, fingerprint, "source_remote_unreadable");
        var fields = read.Output.Trim().Split('\t');
        return fields.Length == 2 && fields[1] == sourceFullRef ? new(fields[0], fingerprint, null)
            : new(null, fingerprint, "source_remote_response_invalid");
    }

    public void SetRemoteSource(string sha) => _remoteSource = sha;

    public string SeedCommit(string treeFrom, params string[] parents)
    {
        var sha = NextOid();
        _objects[sha] = new Commit(sha, parents, _objects[treeFrom].Tree);
        return sha;
    }

    /// <summary>A commit that changes one file of its parent. No branch moves.</summary>
    public string SeedChange(string parent, string path, string content)
    {
        var sha = NextOid();
        _objects[sha] = new Commit(sha, [parent], _objects[parent].Tree.SetItem(path, new TrackedFile("100644", content)));
        return sha;
    }

    public string AdvanceRemoteSource()
    {
        var sha = NextOid();
        _objects[sha] = new Commit(sha, [_remoteSource], _objects[_remoteSource].Tree);
        _remoteSource = sha;
        return sha;
    }

    /// <summary>CARD-0711: move the observed target tip to a child of itself.</summary>
    public string AdvanceRemoteTarget(string? path = null, string content = "")
    {
        var sha = NextOid();
        var tree = _objects[_remoteTarget].Tree;
        _objects[sha] = new Commit(sha, [_remoteTarget], path is null ? tree : tree.SetItem(path, new TrackedFile("100644", content)));
        _remoteTarget = sha;
        return sha;
    }

    public string DivergeRemoteSource()
    {
        var sha = NextOid();
        _objects[sha] = new Commit(sha, [SeedSha], _objects[SeedSha].Tree);
        _remoteSource = sha;
        return sha;
    }

    public void RewindSource(string sha)
    {
        _sourceHead = sha;
        _refs[_sourceBranch] = sha;
        _worktrees[Source] = _worktrees[Source] with { Head = sha };
    }

    public void MarkSourceSequencer() => Directory.CreateDirectory(Path.Combine(SourceGitDirectory, "rebase-apply"));

    public void SwitchSourceBranch(string branch)
    {
        var full = branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;
        _sourceBranch = full;
        _refs[full] = _sourceHead;
        _worktrees[Source] = _worktrees[Source] with { Branch = full };
        WriteHeadFiles();
    }

    public void SetEndpoint(string endpoint) => _endpoint = endpoint.Replace('\\', '/');

    public async Task<LandingGitResult> PinAsync(string repository, string recoveryRef, string sha, CancellationToken ct)
    {
        if (sha.Length is not (40 or 64)) return new(1, "", "invalid_recovery_identity");
        if (_refs.TryGetValue(recoveryRef, out var existing))
            return existing == sha ? new(0, "", "") : new(1, "", "recovery_ref_collision");
        var existence = await RunAsync(repository, ["show-ref", "--exists", recoveryRef], ct);
        if (existence.ExitCode != 2) return new(1, "", "recovery_ref_query_error");
        return await RunAsync(repository, ["update-ref", recoveryRef, sha, new string('0', sha.Length)], ct);
    }

    public Task<LandingGitResult> PushAsync(string repository, LandingDestination destination, string sha, CancellationToken ct)
        => RunAsync(repository, ["push", _endpoint, $"{sha}:{destination.FullRef}"], ct);

    public Task<LandingGitResult> PushOwnedAsync(string repository, LandingDestination destination, string sha,
        Func<int, long, CancellationToken, Task> started, CancellationToken ct)
        => RunOwnedAsync(repository, ["push", _endpoint, $"{sha}:{destination.FullRef}"], started, ct);

    public async Task<LandingGitResult> PushSourceOwnedAsync(string repository, string sourceFullRef, string sha,
        string? expectedRemoteSha, string expectedFingerprint, Func<int, long, CancellationToken, Task> started, CancellationToken ct)
    {
        if ((await DestinationAsync(repository, sourceFullRef, ct)).Fingerprint != expectedFingerprint)
            return new(1, "", "source_remote_endpoint_changed");
        return await RunOwnedAsync(repository, ["push", _endpoint, $"--force-with-lease={sourceFullRef}:{expectedRemoteSha ?? ""}",
            $"{sha}:{sourceFullRef}"], started, ct);
    }

    public void SetRemoteContainsSource() => _remoteTarget = _sourceHead;

    public void RewriteRemoteAwayFromSource()
    {
        var other = NextOid();
        _objects[other] = new Commit(other, [SeedSha], _objects[SeedSha].Tree);
        _remoteTarget = other;
    }

    public void SetPin(string name, string sha) => _refs[name] = sha;

    public void DeleteRef(string name) => _refs.Remove(name);

    public IReadOnlyDictionary<string, string> Refs => _refs;

    private LandingGitResult ForEachRef(IReadOnlyList<string> args)
    {
        var prefixes = args.Skip(2).ToArray();
        var lines = _refs.Where(p => prefixes.Any(x => p.Key.StartsWith(x, StringComparison.Ordinal)))
            .OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key} {p.Value}\n");
        return new(0, string.Concat(lines), "");
    }

    /// <summary>CARD-1432 D-3: one all-or-nothing <c>update-ref --stdin</c> delete transaction.</summary>
    public async Task<LandingGitResult> UpdateRefsAsync(string repository, IReadOnlyList<(string Ref, string Oid)> deletes,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string[] arguments = ["update-ref", "--stdin"];
        Trace.Add(arguments);
        Commands.Add((repository, arguments));
        if (BeforeCommand is not null && await BeforeCommand(repository, arguments) is { } injected) return injected;
        var result = deletes.All(d => _refs.TryGetValue(d.Ref, out var have) && have == d.Oid)
            ? new LandingGitResult(0, "", "") : new LandingGitResult(128, "", "git_exit_128");
        if (result.Succeeded) foreach (var d in deletes) _refs.Remove(d.Ref);
        if (AfterCommand is not null) await AfterCommand(repository, arguments, result);
        return result;
    }

    public void LockSource() => _sourceLocked = true;

    public void SetSourcePrunable() => _sourcePrunable = true;

    // Git's word for a registered worktree whose .git file is gone; a locked one is never prunable.
    private bool SourcePrunable => _sourcePrunable || !_sourceLocked && !File.Exists(Path.Combine(Source, ".git"));

    public void SetAmbiguousTargetRegistrations()
    {
        var extra = Path.Combine(Root, "canonical-alias");
        Directory.CreateDirectory(extra);
        _worktrees[extra] = new Worktree(extra, TargetRef, _targetHead);
        var admin = Path.Combine(CommonDir, "worktrees", "canonical-alias");
        Directory.CreateDirectory(admin);
        File.WriteAllText(Path.Combine(admin, "HEAD"), $"ref: {TargetRef}\n");
        File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(extra, ".git") + "\n");
    }

    public void SetTargetLocked() => _targetLocked = true;
    public void SetTargetPrunable() => _targetPrunable = true;

    private async Task<LandingGitResult> ExecuteAsync(string repository, IReadOnlyList<string> arguments,
        Func<int, long, CancellationToken, Task>? started, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ValidateCommand(arguments);
        Trace.Add(arguments.ToArray());
        Commands.Add((repository, arguments.ToArray()));
        if (BeforeCommand is not null && await BeforeCommand(repository, arguments) is { } injected)
            return injected;
        if (BeforeObservedCommand is not null) await BeforeObservedCommand(arguments);
        if (started is not null)
        {
            OwnedTrace.Add(arguments.ToArray());
            var pid = ++_pid;
            var ticks = DateTime.UtcNow.Ticks;
            await started(pid, ticks, ct);
        }
        var result = Dispatch(repository, arguments);
        if (AfterCommand is not null) await AfterCommand(repository, arguments, result);
        return result;
    }

    private void ValidateCommand(IReadOnlyList<string> args)
    {
        // Validate the entire vector before fault hooks or owned-process callbacks. A
        // recognized verb is not evidence that this model implements its options.
        var supported = args switch
        {
            ["rev-parse", "--path-format=absolute", "--git-common-dir"] => true,
            ["rev-parse", "--absolute-git-dir"] => true,
            // The last three are what a test looks at: a tree, a parent, a staged file.
            ["rev-parse", var revision] => IsRevision(revision) || revision.EndsWith("^{tree}", StringComparison.Ordinal) && LooksOid(revision[..^7])
                || revision.EndsWith('^') && LooksOid(revision[..^1]) || revision.StartsWith(':') && IsRelativeFile(revision[1..]),
            ["rev-parse", "--verify", var revision] => IsRevision(revision),
            // IGitRepository.ResolveCommitAsync's form: a missing revision exits 1 with nothing on stderr.
            ["rev-parse", "--verify", "--quiet", var revision] => IsRevision(revision),
            ["write-tree"] => true,
            ["commit-tree", var tree, "-m", _] => LooksOid(tree),
            ["symbolic-ref", "-q", var name] => name == "HEAD" || IsFullRef(name),
            ["show-ref", "--exists", var name] => IsFullRef(name),
            ["show-ref", "--verify", "--hash", var name] => IsFullRef(name),
            ["status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none"] => true,
            ["ls-files", "--others", "--ignored", "--exclude-standard", "-z"] => true,
            // CARD-1717: the guarded removal's late-untracked check lists the tracked index.
            ["ls-files", "-z"] => true,
            ["ls-files", "--stage", "-z"] => true,
            ["ls-tree", "-r", "-z", "--full-tree", var revision] => IsRevision(revision),
            // Asked in the root of a checkout, where it lists the same as with --full-tree.
            ["ls-tree", "-r", "-z", var revision] => IsRevision(revision),
            ["show", "--no-textconv", var blob] => blob.Split(':', 2) is [var commit, var path] && LooksOid(commit) && IsRelativeFile(path),
            ["diff-tree", "--no-commit-id", "--raw", "-r", "-z", "--no-abbrev", "--no-ext-diff",
                "--no-textconv", "--find-renames", var from, var to, "--"] => LooksOid(from) && LooksOid(to),
            ["-c", "core.safecrlf=false", "hash-object", "--", ..] =>
                args.Count > 4 && args.Skip(4).All(path => IsRelativeFile(path, afterSeparator: true)),
            ["worktree", "list", "--porcelain", "-z"] => true,
            ["worktree", "remove", "--registration-only", var path] => PathsEqual(path, Source),
            ["worktree", "remove", var path] => PathsEqual(path, Source),
            ["worktree", "add", "--force", var path, var branch] => Path.IsPathRooted(path) && IsFullRef("refs/heads/" + branch),
            ["worktree", "add", "--detach", var path, var sha] => Path.IsPathRooted(path) && LooksOid(sha),
            ["merge", "--ff-only", var sha] => LooksOid(sha),
            ["worktree", "add", var path, var branch] => Path.IsPathRooted(path) && IsFullRef("refs/heads/" + branch),
            ["worktree", "lock", var path] => PathsEqual(path, Source),
            ["worktree", "lock", "--reason", "antiphon-land", var path] => IsLandPath(path),
            ["worktree", "add", "--detach", "--force", "--force", var path, var sha] => IsLandPath(path) && LooksOid(sha),
            ["reset", "--hard", var sha] => LooksOid(sha),
            ["cherry", var upstream, var head] => LooksOid(upstream) && LooksOid(head),
            ["clean", "-fdx"] => true,
            ["rebase" or "cherry-pick" or "revert", "--quit"] => true,
            ["cherry-pick" or "revert" or "merge", "--abort"] => true,
            ["status", "--porcelain=v1", "-z", "--untracked-files=no"] => true,
            ["update-ref", "--no-deref", var name, var sha, var expected] when name != "-d" => IsFullRef(name) && LooksOid(sha) && LooksOid(expected),
            ["fetch", "--no-tags", "--no-write-fetch-head", var endpoint, var spec] =>
                endpoint == _endpoint && IsSourceOrTargetFetch(spec),
            ["ls-remote", "--refs", "--exit-code", var endpoint, var fullRef] =>
                endpoint == _endpoint && (fullRef == TargetRef || fullRef == SourceRef),
            ["merge-base", "--is-ancestor", var source, var target] => LooksOid(source) && LooksOid(target),
            ["rev-list", "--parents", "--max-count=1", var tip] => LooksOid(tip),
            // CARD-1637: the land conflict path scans target..source for a merge commit.
            ["rev-list", "--min-parents=2", "--max-count=1", var range] => IsOidRange(range),
            // CARD-1432 S2: the land ref retention list of one task.
            ["for-each-ref", "--format=%(refname) %(objectname)", var land, var progress] =>
                land.StartsWith("refs/antiphon/land/", StringComparison.Ordinal) && land.EndsWith('/')
                && progress.StartsWith("refs/antiphon/progress/", StringComparison.Ordinal) && progress.EndsWith('/'),
            ["update-ref", var name, var sha, var expected] => IsFullRef(name) && LooksOid(sha) && LooksOid(expected),
            ["update-ref", "-d", var name] => IsFullRef(name),
            ["update-ref", var name, var sha] => IsFullRef(name) && LooksOid(sha),
            ["update-ref", "--no-deref", "-d", var name, var expected] => IsFullRef(name) && LooksOid(expected),
            ["rebase", "--abort"] => true,
            ["-c", "rebase.autoStash=false", "-c", "rebase.updateRefs=false", "rebase", var sha] => LooksOid(sha),
            ["-c", "merge.autoStash=false", "merge", "--ff-only", var sha] => LooksOid(sha),
            ["diff", "--name-only", "--diff-filter=U", "-z"] => true,
            ["diff", "--cached"] => true,
            ["commit", "-m", var message] => !string.IsNullOrEmpty(message),
            ["commit", "--allow-empty", "-m", var message] => !string.IsNullOrEmpty(message),
            ["checkout", "--detach"] => true,
            ["checkout", "-b", var branch] => IsFullRef("refs/heads/" + branch),
            ["add", var path] => path == "." || IsRelativeFile(path),
            ["push", var endpoint, var spec] => endpoint == _endpoint && IsPushSpec(spec),
            ["push", var endpoint, var lease, var spec] => endpoint == _endpoint && IsPushSpec(spec)
                && lease.StartsWith($"--force-with-lease={SourceRef}:", StringComparison.Ordinal) && spec.EndsWith(":" + SourceRef, StringComparison.Ordinal),
            _ => false,
        };
        if (!supported) throw Unsupported(args);
    }

    private bool IsSourceOrTargetFetch(string spec)
    {
        var colon = spec.LastIndexOf(':');
        if (colon <= 0) return false;
        var from = spec[..colon];
        var pin = spec[(colon + 1)..];
        return (from == TargetRef || from == SourceRef) && IsFullRef(pin);
    }

    private bool IsPushSpec(string spec)
    {
        var parts = spec.Split(':');
        return parts.Length == 2 && LooksOid(parts[0]) && (parts[1] == TargetRef || parts[1] == SourceRef);
    }

    private static bool IsFullRef(string name) => name.StartsWith("refs/", StringComparison.Ordinal)
        && name.Split('/').All(part => part.Length > 0 && !part.StartsWith('.') && !part.EndsWith('.')
            && !part.EndsWith(".lock", StringComparison.Ordinal)
            && part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
        && !name.Contains("..", StringComparison.Ordinal);

    private static bool IsRevision(string revision)
    {
        var name = revision.EndsWith("^{commit}", StringComparison.Ordinal) ? revision[..^9] : revision;
        return name == "HEAD" || LooksOid(name) || IsFullRef(name);
    }

    private static bool IsRelativeFile(string path, bool afterSeparator = false) => !string.IsNullOrWhiteSpace(path)
        && !Path.IsPathRooted(path) && (afterSeparator || !path.StartsWith('-'))
        && path.Replace('\\', '/').Split('/').All(part => part is not ("" or "." or "..") && !part.Contains(':'));

    // S4a reads the same index before and after the source directory's rename. The
    // set-aside path still has the source's Git administration until unregister.
    private bool IsSourceIndex(string directory) => IsSource(directory) || PathsEqual(directory,
        Antiphon.Server.Infrastructure.Git.WorktreeSetAside.SetAsidePath(Source));

    private ImmutableDictionary<string, TrackedFile> IndexTree(string directory)
    {
        if (LandAt(directory) is { } land) return _objects[land.Head].Tree;
        var source = IsSourceIndex(directory);
        var index = source ? _index : _targetIndex;
        var modes = source ? _indexModes : _targetIndexModes;
        return index.ToImmutableDictionary(p => p.Key,
            p => new TrackedFile(modes.GetValueOrDefault(p.Key, "100644"), p.Value), StringComparer.Ordinal);
    }

    private LandingGitResult ListFiles(string directory, IReadOnlyList<string> args)
    {
        if (args.Contains("--ignored"))
            return new(0, string.Concat(IgnoredPaths().Select(path => path + "\0")), "");
        var staged = args.Contains("--stage");
        var rows = IndexTree(directory).OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => staged ? $"{p.Value.Mode} {BlobOf(p.Value.Content)} 0\t{p.Key}\0" : p.Key + "\0");
        return new(0, string.Concat(rows), "");
    }

    private LandingGitResult ListTree(string directory, string revision)
    {
        var resolved = RevParse(directory, ["rev-parse", "--verify", revision]);
        if (!resolved.Succeeded || !_objects.TryGetValue(resolved.Output.Trim(), out var commit))
            return new(128, "", "git_exit_128") { WroteStandardError = true };
        return new(0, string.Concat(commit.Tree.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => $"{p.Value.Mode} blob {BlobOf(p.Value.Content)}\t{p.Key}\0")), "");
    }

    private LandingGitResult DiffTree(string from, string to)
    {
        if (!_objects.TryGetValue(from, out var before) || !_objects.TryGetValue(to, out var after))
            return new(128, "", "git_exit_128") { WroteStandardError = true };

        // The policy checks both paths of a rename, so a delete and an add carry the same inputs.
        var output = new StringBuilder();
        var zero = new string('0', 40);
        foreach (var path in before.Tree.Keys.Union(after.Tree.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            before.Tree.TryGetValue(path, out var oldFile);
            after.Tree.TryGetValue(path, out var newFile);
            if (oldFile == newFile) continue;
            var status = oldFile is null ? 'A' : newFile is null ? 'D'
                : oldFile.Mode[..3] == newFile.Mode[..3] ? 'M' : 'T';
            var oldId = oldFile is null ? zero : BlobOf(oldFile.Content);
            var newId = newFile is null ? zero : BlobOf(newFile.Content);
            output.Append($":{oldFile?.Mode ?? "000000"} {newFile?.Mode ?? "000000"} {oldId} {newId} {status}\0{path}\0");
        }
        return new(0, output.ToString(), "");
    }

    /// <summary>One name for the same files, not the one real Git would give them.</summary>
    private static string TreeOf(ImmutableDictionary<string, TrackedFile> tree) => BlobOf(string.Concat(
        tree.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Value.Mode} {BlobOf(p.Value.Content)}\t{p.Key}\0")));

    private static string BlobOf(string content)
    {
        using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(content));
        return BlobOf(bytes);
    }

    private static string BlobOf(Stream bytes)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes($"blob {bytes.Length}\0"));
        var buffer = new byte[8192];
        int read;
        while ((read = bytes.Read(buffer)) != 0) hash.AppendData(buffer.AsSpan(0, read));
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static LandingGitResult HashObjects(string directory, IEnumerable<string> paths)
    {
        var output = new StringBuilder();
        foreach (var path in paths)
        {
            try
            {
                // This fixture stages literal file bytes (no clean filters or autocrlf).
                // Hash the working file, never the index or the committed version.
                using var bytes = File.OpenRead(Path.Combine(directory, path));
                output.Append(BlobOf(bytes)).Append('\n');
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return new(128, output.ToString(), "git_exit_128") { WroteStandardError = true }; }
        }
        return new(0, output.ToString(), "");
    }

    private LandingGitResult Dispatch(string repository, IReadOnlyList<string> args)
    {
        if (!IsCheckout(repository))
            return new(128, "", "fatal: not a git repository") { WroteStandardError = true };
        if (args.Count == 0) throw Unsupported(args);
        if (args[0] == "ls-files") return ListFiles(repository, args);
        if (args[0] == "ls-tree") return ListTree(repository, args[^1]);
        if (args[0] == "show")
            return args[^1].Split(':', 2) is var blob && _objects.TryGetValue(blob[0], out var shown) && shown.Tree.TryGetValue(blob[1], out var content)
                ? new(0, content.Content, "") : new(128, "", "git_exit_128") { WroteStandardError = true };
        if (args[0] == "diff-tree") return DiffTree(args[^3], args[^2]);
        if (args[0] == "-c" && args[2] == "hash-object") return HashObjects(repository, args.Skip(4));
        if (LandAt(repository) is { } landTree) return DispatchLand(landTree, args);
        if (args[0] == "rev-parse") return RevParse(repository, args);
        if (args[0] == "symbolic-ref") return SymbolicRef(repository, args);
        if (args[0] == "show-ref") return ShowRef(args);
        if (args[0] == "for-each-ref") return ForEachRef(args);
        if (args[0] == "status") return new(0, StatusOutput(IsSource(repository), untrackedFiles: !args.Contains("--untracked-files=no")), "");
        if (args[0] == "worktree" && args.Count > 1 && args[1] == "list") return WorktreeList();
        if (args[0] == "worktree" && args.Count > 1 && args[1] == "remove") return WorktreeRemove(args);
        if (args[0] == "worktree" && args.Count > 1 && args[1] == "lock")
        {
            if (LandAt(args[^1]) is { } locked) File.WriteAllText(Path.Combine(locked.Admin, "locked"), "antiphon-land");
            else _sourceLocked = true;
            return new(0, "", "");
        }
        if (args is ["worktree", "add", _, _] or ["worktree", "add", "--force", _, _] or ["worktree", "add", "--detach", _, _])
            return AddCheckout(args[^2], args[^1], detached: args.Contains("--detach"), force: args.Contains("--force"));
        if (args[0] == "worktree" && args.Count > 1 && args[1] == "add")
        {
            var path = Path.GetFullPath(args[^2]);
            var added = new LandTree(path, IsRebasePath(path) ? LandAdmin + "-rebase" : LandAdmin, args[^1]);
            _landTrees.RemoveAll(t => PathsEqual(t.Path, path));
            _landTrees.Add(added);
            Directory.CreateDirectory(path);
            File.WriteAllText(Path.Combine(path, ".git"), "gitdir: " + added.Admin + "\n");
            _worktrees[path] = new Worktree(path, "", added.Head);
            WriteHeadFiles();
            return new(0, "", "");
        }
        if (args is ["reset", "--hard", var back] && IsSource(repository))
        {
            if (!_objects.TryGetValue(back, out var commit)) return new(128, "", "git_exit_128") { WroteStandardError = true };
            foreach (var path in _index.Keys.Except(commit.Tree.Keys, StringComparer.Ordinal).ToArray())
            {
                _index.Remove(path);
                _indexModes.Remove(path);
                File.Delete(Path.Combine(Source, path));
            }
            foreach (var (path, file) in commit.Tree)
            {
                _index[path] = file.Content;
                _indexModes[path] = file.Mode;
                _untracked.Remove(path);
                Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Source, path))!);
                File.WriteAllText(Path.Combine(Source, path), file.Content);
            }
            SetHeadFiles(commit.Tree);
            SetHead(repository, back);
            return new(0, "", "");
        }
        if (args is ["cherry", var upstream, var head]) return Cherry(upstream, head);
        if (args is ["write-tree"]) return new(0, TreeOf(IndexTree(repository)) + "\n", "");
        if (args is ["commit-tree", var treeId, ..])
        {
            var (made, tree) = (NextOid(), _objects.Values.First(c => TreeOf(c.Tree) == treeId).Tree);
            _objects[made] = new Commit(made, [], tree);
            return new(0, made + "\n", "");
        }
        if (args is ["reset", "--hard", var reset] && !IsSource(repository) && !IsRemote(repository))
        {
            CheckOutTarget(_objects[_targetHead].Tree, _objects[reset].Tree);
            SetHead(repository, reset);
            return new(0, "", "");
        }
        if (args[0] == "ls-remote")
        {
            var fullRef = args[^1];
            if (fullRef == SourceRef)
            {
                if (RemoteSourceMissing) return new(2, "", "git_exit_2");
                if (SourceReadError is not null) return new(1, "", SourceReadError);
                return new(0, $"{_remoteSource}\t{SourceRef}\n", "");
            }
            if (fullRef == TargetRef && !RemoteTargetMissing)
                return new(0, $"{_remoteTarget}\t{TargetRef}\n", "");
            return new(2, "", "git_exit_2");
        }
        if (args[0] == "fetch")
        {
            var dest = args[^1];
            var colon = dest.LastIndexOf(':');
            if (colon > 0)
            {
                var from = dest[..colon];
                var pin = dest[(colon + 1)..];
                if (from == TargetRef && RemoteTargetMissing) return new(128, "", "git_exit_128");
                if (File.Exists(Path.Combine(CommonDir, pin + ".lock"))) return new(1, "", "git_exit_1");
                _refs[pin] = from == SourceRef || from.StartsWith(SourceRef, StringComparison.Ordinal) ? _remoteSource : _remoteTarget;
            }
            return new(0, "", "");
        }
        if (args[0] == "merge-base" && args.Contains("--is-ancestor"))
        {
            if (OnAncestorCheck is not null) OnAncestorCheck().GetAwaiter().GetResult();
            var source = args[^2];
            var observed = args[^1];
            return new(IsAncestor(source, observed) ? 0 : 1, "", "");
        }
        if (args is ["rev-list", "--parents", .., var tip])
            return _objects.TryGetValue(tip, out var node)
                ? new(0, string.Join(" ", node.Parents.Prepend(tip)) + "\n", "")
                : new(128, "", "unknown object");
        if (args[0] == "rev-list") return MergeScan(args[^1]);
        if (args[0] == "update-ref") return IsRemote(repository) ? UpdateRemoteTarget(args) : UpdateRef(args);
        // CARD-0688 D-12: no production caller rebases or fast-forwards the task worktree any more.
        if (args.Contains("rebase") || args.Contains("merge") && IsSource(repository)) throw Unsupported(args);
        if (args.Contains("merge") && args.Contains("--ff-only"))
        {
            var sha = args[^1];
            if (!IsAncestor(_targetHead, sha)) return new(128, "", "git_exit_128");
            CheckOutTarget(_objects[_targetHead].Tree, _objects[sha].Tree);
            _targetHead = sha;
            _refs[TargetRef] = sha;
            _worktrees[Repository] = _worktrees[Repository] with { Head = sha };
            return new(0, "", "");
        }
        if (args[0] == "diff")
        {
            if (args.Contains("--cached"))
            {
                var index = IsSource(repository) ? _index : _targetIndex;
                var files = IsSource(repository) ? _files : _targetFiles;
                var staged = new StringBuilder();
                foreach (var (path, content) in index)
                    if (!files.TryGetValue(path, out var committed) || committed != content)
                        staged.Append(content);
                return new(0, staged.ToString(), "");
            }
            return new(0, "", "");
        }
        if (args[0] == "commit")
        {
            var files = IsSource(repository) ? _files : _targetFiles;
            var index = IsSource(repository) ? _index : _targetIndex;
            foreach (var (path, content) in index.ToArray())
                files[path] = content;
            (IsSource(repository) ? _untracked : _targetUntracked).Clear();
            var sha = NextOid();
            _objects[sha] = new Commit(sha, [HeadOf(repository)], IndexTree(repository));
            SetHead(repository, sha);
            return new(0, "", "");
        }
        if (args is ["checkout", "--detach"])
        {
            if (!IsSource(repository)) { DetachTarget(); return new(0, "", ""); }
            _sourceBranch = "";
            _worktrees[Source] = _worktrees[Source] with { Branch = "" };
            WriteHeadFiles();
            return new(0, "", "");
        }
        if (args[0] == "checkout" && args.Contains("-b"))
        {
            var branch = args[^1];
            var full = branch.StartsWith("refs/", StringComparison.Ordinal) ? branch : "refs/heads/" + branch;
            _refs[full] = HeadOf(repository);
            if (IsSource(repository))
            {
                _sourceBranch = full;
                _worktrees[Source] = _worktrees[Source] with { Branch = full };
            }
            else
            {
                _targetBranch = full;
                _worktrees[Repository] = _worktrees[Repository] with { Branch = full };
            }
            WriteHeadFiles();
            return new(0, "", "");
        }
        if (args[0] == "add")
        {
            var name = args[^1] == "." ? null : args[^1];
            var root = WorktreePath(repository);
            var map = IsSource(repository) ? _untracked : _targetUntracked;
            var index = IsSource(repository) ? _index : _targetIndex;
            var modes = IsSource(repository) ? _indexModes : _targetIndexModes;
            IEnumerable<string> names = name is null
                ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(root, p).Replace('\\', '/'))
                    .Where(p => p != ".git" && !p.StartsWith(".git/", StringComparison.Ordinal) && !IsIgnored(p))
                : [name];
            foreach (var item in names)
            {
                var disk = Path.Combine(root, item);
                string? content = File.Exists(disk) ? File.ReadAllText(disk)
                    : map.TryGetValue(item, out var u) ? u : null;
                if (content is null) continue;
                var link = new FileInfo(disk).LinkTarget;
                if (link is not null) content = link;
                index[item] = content;
                modes[item] = link is not null ? "120000"
                    : !OperatingSystem.IsWindows() && File.GetUnixFileMode(disk).HasFlag(UnixFileMode.UserExecute)
                        ? "100755" : "100644";
                map.Remove(item);
            }
            return new(0, "", "");
        }
        if (args[0] == "push")
        {
            var spec = args[^1];
            var colon = spec.IndexOf(':');
            var sha = spec[..colon];
            var dest = spec[(colon + 1)..];
            if (dest == TargetRef || dest.EndsWith("/master", StringComparison.Ordinal))
            {
                if (!IsAncestor(_remoteTarget, sha))
                    return new(1, "", "git_exit_1");
                _remoteTarget = sha;
            }
            if (dest == SourceRef)
            {
                if (args.Count == 4 && args[2][(args[2].IndexOf(':') + 1)..] != (RemoteSourceMissing ? "" : _remoteSource))
                    return new(1, "", "git_exit_1") { WroteStandardError = true };
                _remoteSource = sha;
                RemoteSourceMissing = false;
            }
            return new(0, "", "");
        }
        throw Unsupported(args);
    }

    /// <summary>A detached land worktree: reset, clean, rebase (moving only its own HEAD), reads and aborts.</summary>
    private LandingGitResult DispatchLand(LandTree tree, IReadOnlyList<string> args)
    {
        void Move(string sha)
        {
            tree.Head = sha;
            _worktrees[tree.Path] = _worktrees[tree.Path] with { Head = sha };
            WriteHeadFiles();
        }
        switch (args)
        {
            case ["rev-parse", "--absolute-git-dir"]:
                return new(0, tree.Admin + "\n", "");
            case ["rev-parse", .., var revision] when revision is "HEAD" or "HEAD^{commit}":
                return new(0, tree.Head + "\n", "");
            case ["symbolic-ref", "-q", "HEAD"]:
                return new(1, "", "git_exit_1");
            case ["status", ..]:
                return new(0, "", "");
            case ["reset", "--hard", var sha]:
                if (!_objects.ContainsKey(sha)) return new(128, "", "git_exit_128");
                Move(sha);
                return new(0, "", "");
            case ["clean", "-fdx"]:
                return new(0, "", "");
            case [_, "--abort"] or [_, "--quit"]:
                foreach (var marker in new[] { "rebase-merge", "rebase-apply", "sequencer" })
                    if (Directory.Exists(Path.Combine(tree.Admin, marker))) Directory.Delete(Path.Combine(tree.Admin, marker), true);
                return new(0, "", "");
            case ["diff", "--name-only", "--diff-filter=U", "-z"]:
                return new(0, "", "");
        }
        if (args.Contains("rebase"))
        {
            var onto = args[^1];
            // Nothing to replay: Git keeps the commit, or moves to the base when the base already has it. A merge
            // commit above the base is flattened, so that history is always replayed.
            if (!IsLinearFrom(onto, tree.Head))
            {
                if (IsAncestor(tree.Head, onto)) Move(onto);
                else
                {
                    var merged = Replay(tree.Head, onto);
                    var rebased = NextOid();
                    _objects[rebased] = new Commit(rebased, [onto], merged);
                    Move(rebased);
                }
            }
            return new(0, "", "") { RebaseHeadSha = tree.Head };
        }
        throw Unsupported(args);
    }

    private bool IsLinearFrom(string onto, string head)
    {
        while (head != onto)
        {
            if (_objects[head].Parents is not [var parent]) return false;
            head = parent;
        }
        return true;
    }

    /// <summary>The tree of <paramref name="onto"/> with the changes <paramref name="head"/> made since they parted. Two
    /// different changes of one path would be a conflict, which a test injects; this model never decides one.</summary>
    private ImmutableDictionary<string, TrackedFile> Replay(string head, string onto)
    {
        var fork = head;
        while (!IsAncestor(fork, onto)) fork = _objects[fork].Parents[0];
        var (before, ours, theirs) = (_objects[fork].Tree, _objects[head].Tree, _objects[onto].Tree);
        var result = theirs;
        foreach (var path in before.Keys.Union(ours.Keys, StringComparer.Ordinal))
        {
            var (was, now, there) = (before.GetValueOrDefault(path), ours.GetValueOrDefault(path), theirs.GetValueOrDefault(path));
            if (now == was || now == there) continue;
            if (there != was) throw Unknown($"ControlledLandingGit does not model a rebase conflict: {path}");
            result = now is null ? result.Remove(path) : result.SetItem(path, now);
        }
        return result;
    }

    private void CheckOutTarget(ImmutableDictionary<string, TrackedFile> before, ImmutableDictionary<string, TrackedFile> after)
    {
        foreach (var path in before.Keys.Union(after.Keys, StringComparer.Ordinal))
        {
            if (before.GetValueOrDefault(path) == after.GetValueOrDefault(path)) continue;
            var disk = Path.Combine(Repository, path);
            if (after.TryGetValue(path, out var file))
            {
                _targetFiles[path] = _targetIndex[path] = file.Content;
                _targetIndexModes[path] = file.Mode;
                Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
                File.WriteAllText(disk, file.Content);
            }
            else
            {
                _targetFiles.Remove(path);
                _targetIndex.Remove(path);
                _targetIndexModes.Remove(path);
                File.Delete(disk);
            }
        }
    }

    private LandingGitResult RevParse(string repository, IReadOnlyList<string> args)
    {
        if (args.Contains("--git-common-dir") || args.Contains("--path-format=absolute") && args.Contains("--git-common-dir"))
            return new(0, Path.GetFullPath(IsRemote(repository) ? Remote : CommonDir) + "\n", "");
        if (args.Contains("--absolute-git-dir"))
            return new(0, Path.GetFullPath(IsSource(repository) ? SourceGitDirectory : GitDirectory) + "\n", "");
        var spec = args.Last(a => a != "rev-parse" && a != "--verify" && !a.StartsWith("--", StringComparison.Ordinal));
        if (spec.EndsWith("^{commit}", StringComparison.Ordinal)) spec = spec[..^9];
        if (spec.StartsWith(':'))
            return IndexTree(repository).TryGetValue(spec[1..], out var staged) ? new(0, BlobOf(staged.Content) + "\n", "") : new(128, "", "git_exit_128");
        if (spec.EndsWith("^{tree}", StringComparison.Ordinal) && _objects.TryGetValue(spec[..^7], out var whole)) return new(0, TreeOf(whole.Tree) + "\n", "");
        if (spec.EndsWith('^') && _objects.TryGetValue(spec[..^1], out var child) && child.Parents.Length > 0) return new(0, child.Parents[0] + "\n", "");
        if (spec is "HEAD") return new(0, HeadOf(repository) + "\n", "");
        // The remote has its own branches; the local ones have the same names and never answer for it.
        if (IsRemote(repository))
        {
            if (spec == TargetRef && !RemoteTargetMissing) return new(0, _remoteTarget + "\n", "");
            if (spec == SourceRef && !RemoteSourceMissing) return new(0, _remoteSource + "\n", "");
        }
        else if (_refs.TryGetValue(spec, out var sha) || _refs.TryGetValue("refs/heads/" + spec, out sha))
            return new(0, sha + "\n", "");
        if (_objects.ContainsKey(spec)) return new(0, spec + "\n", "");
        return args.Contains("--quiet") ? new(1, "", "git_exit_1") : new(128, "", "git_exit_128");
    }

    private LandingGitResult SymbolicRef(string repository, IReadOnlyList<string> args)
    {
        var name = args[^1];
        if (name == "HEAD")
        {
            var branch = IsSource(repository) ? _sourceBranch : _targetDetached ? "" : _targetBranch;
            if (branch.Length != 0) return new(0, branch + "\n", "");
        }
        return new(1, "", "git_exit_1");
    }

    private LandingGitResult ShowRef(IReadOnlyList<string> args)
    {
        var name = args[^1];
        if (args.Contains("--exists"))
        {
            if (_existsErrorExit is int err && err != 0) return new(err, "", "git_exit_" + err);
            return new(_refs.ContainsKey(name) ? 0 : 2, "", _refs.ContainsKey(name) ? "" : "git_exit_2");
        }
        if (_refs.TryGetValue(name, out var sha))
            return new(0, args.Contains("--hash") || args.Contains("--verify") ? sha + "\n" : $"{sha} {name}\n", "");
        return new(128, "", "git_exit_128") { WroteStandardError = true };
    }

    /// <summary>A checkout somebody makes by hand, outside the land's own worktrees.</summary>
    private LandingGitResult AddCheckout(string checkout, string what, bool detached, bool force)
    {
        var branch = detached ? "" : "refs/heads/" + what;
        if (!detached && (!_refs.TryGetValue(branch, out what!) || !force && _worktrees.Values.Any(w => w.Branch == branch)))
            return new(128, "", "git_exit_128");
        foreach (var (path, file) in _objects[what].Tree)
        {
            var disk = Path.Combine(checkout, path);
            Directory.CreateDirectory(Path.GetDirectoryName(disk)!);
            File.WriteAllText(disk, file.Content);
        }
        var admin = Path.Combine(CommonDir, "worktrees", Path.GetFileName(checkout));
        Directory.CreateDirectory(admin);
        File.WriteAllText(Path.Combine(checkout, ".git"), "gitdir: " + admin + "\n");
        File.WriteAllText(Path.Combine(admin, "HEAD"), detached ? what + "\n" : $"ref: {branch}\n");
        File.WriteAllText(Path.Combine(admin, "gitdir"), Path.Combine(checkout, ".git") + "\n");
        _worktrees[checkout] = new Worktree(checkout, branch, what);
        return new(0, "", "");
    }

    private LandingGitResult UpdateRemoteTarget(IReadOnlyList<string> args)
    {
        if (args is ["update-ref", var branch, var tip, var was] && branch == SourceRef)
        {
            if (was != _remoteSource) return new(128, "", "git_exit_128") { WroteStandardError = true };
            _remoteSource = tip;
            return new(0, "", "");
        }
        if (!args.Contains(TargetRef)) throw Unsupported(args);
        if (args is [_, "--no-deref", _, _, var expected] && expected != _remoteTarget) return new(1, "", "git_exit_1") { WroteStandardError = true };
        RemoteTargetMissing = args.Contains("-d");
        if (!RemoteTargetMissing) _remoteTarget = args[2];
        return new(0, "", "");
    }

    private LandingGitResult UpdateRef(IReadOnlyList<string> args)
    {
        if (args.Contains("-d"))
        {
            var name = args.First(a => a.StartsWith("refs/", StringComparison.Ordinal));
            if (args.Count > args.ToList().IndexOf(name) + 1)
            {
                var expected = args.Last();
                if (LooksOid(expected) && _refs.TryGetValue(name, out var have) && have != expected)
                    return new(1, "", "git_exit_1") { WroteStandardError = true };
            }
            _refs.Remove(name);
            if (name == SourceRef) _sourcePresent = false;
            return new(0, "", "");
        }
        var parts = args.Where(a => a is not "update-ref" and not "--no-deref").ToArray();
        if (parts.Length >= 2)
        {
            var name = parts[0];
            var sha = parts[1];
            if (parts.Length >= 3)
            {
                var expected = parts[2];
                var current = _refs.TryGetValue(name, out var have) ? have : new string('0', sha.Length);
                if (current != expected) return new(128, "", "git_exit_128") { WroteStandardError = true };
            }
            _refs[name] = sha;
            if (name == TargetRef) _targetHead = sha;
            if (name == SourceRef && _sourcePresent && _sourceBranch == SourceRef)
            {
                // HEAD follows the branch; the index and the files stay behind.
                _sourceHead = sha;
                _worktrees[Source] = _worktrees[Source] with { Head = sha };
                if (_objects.TryGetValue(sha, out var moved)) SetHeadFiles(moved.Tree);
            }
            return new(0, "", "");
        }
        throw Unsupported(args);
    }

    private LandingGitResult WorktreeList()
    {
        var sb = new StringBuilder();
        foreach (var wt in _worktrees.Values)
        {
            sb.Append("worktree ").Append(wt.Path).Append('\0');
            // Git reads a worktree without its HEAD file as being on no commit.
            var made = !PathsEqual(wt.Path, Repository) && !PathsEqual(wt.Path, Source) && LandAt(wt.Path) is null;
            var lost = made && !File.Exists(Path.Combine(CommonDir, "worktrees", Path.GetFileName(wt.Path), "HEAD"));
            sb.Append("HEAD ").Append(lost ? new string('0', 40) : wt.Head).Append('\0');
            if (wt.Branch.Length == 0) sb.Append("detached\0");
            else sb.Append("branch ").Append(wt.Branch).Append('\0');
            if (LandAt(wt.Path) is { } tree && File.Exists(Path.Combine(tree.Admin, "locked"))) sb.Append("locked antiphon-land\0");
            if (PathsEqual(wt.Path, Source) && _sourceLocked) sb.Append("locked\0");
            if (PathsEqual(wt.Path, Source) && SourcePrunable) sb.Append("prunable gitdir file points to non-existent location\0");
            if (PathsEqual(wt.Path, Repository) && _targetLocked) sb.Append("locked\0");
            if (PathsEqual(wt.Path, Repository) && _targetPrunable) sb.Append("prunable\0");
            sb.Append('\0');
        }
        return new(0, sb.ToString(), "");
    }

    private LandingGitResult WorktreeRemove(IReadOnlyList<string> args)
    {
        // Only the administrative entry goes; like production, the working tree is never touched.
        var path = args[^1];
        if (!args.Contains("--registration-only"))
        {
            // What a person types: Git deletes a clean tree, ignored files included, and then the entry.
            if (_sourceLocked || StatusOutput(source: true).Length != 0) return new(128, "", "git_exit_128");
            Antiphon.Server.Infrastructure.Git.WorktreeNoFollowDelete.DeleteSettled(path, preserveNestedRepositories: false, AdminDeleteRenames);
        }
        try { _ = File.GetAttributes(path); return new(1, "", "worktree_path_recreated"); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
        if (PathsEqual(path, Source))
        {
            // Drop the administrative entry without traversing the source working tree.
            // The HEAD-file scan must observe the same boundary as the registration model.
            var retired = Antiphon.Server.Infrastructure.Git.WorktreeSetAside.RetiredAdminPath(CommonDir, path);
            Directory.CreateDirectory(Path.GetDirectoryName(retired)!);
            Directory.Move(SourceGitDirectory, retired);
            _sourcePresent = false;
            foreach (var key in _worktrees.Keys.Where(k => PathsEqual(k, path)).ToArray())
                _worktrees.Remove(key);
            // Debug 847c35c6: a scanner holding the freshly written entry refuses one walk (group 141); the
            // settled walk waits it out and re-checks every guard each time.
            Antiphon.Server.Infrastructure.Git.WorktreeNoFollowDelete.DeleteSettled(retired,
                preserveNestedRepositories: false, AdminDeleteRenames);
        }
        return new(0, "", "");
    }

    private string StatusOutput(bool source, bool untrackedFiles = true)
    {
        var files = source ? _files : _targetFiles;
        var index = source ? _index : _targetIndex;
        var untracked = source ? _untracked : _targetUntracked;
        var root = source ? Source : Repository;
        var sb = new StringBuilder();
        foreach (var (path, content) in files)
        {
            var disk = Path.Combine(root, path);
            var live = File.Exists(disk) ? File.ReadAllText(disk) : content;
            var staged = index.TryGetValue(path, out var idx) ? idx : content;
            if (live != staged || staged != content)
                sb.Append(staged != content ? 'M' : ' ').Append(live != staged ? 'M' : ' ').Append(' ').Append(path).Append('\0');
        }
        foreach (var path in untrackedFiles && Directory.Exists(root)
                     ? Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                     : [])
        {
            var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
            if (rel == ".git" || rel.StartsWith(".git/", StringComparison.OrdinalIgnoreCase) || IsIgnored(rel)) continue;
            if (!files.ContainsKey(rel) && !index.ContainsKey(rel) && !untracked.ContainsKey(rel)
                && Path.GetFileName(rel) is not ("keep.txt" or "fixture-owner.txt" or "feature.txt"))
                sb.Append("?? ").Append(rel).Append('\0');
        }
        if (untrackedFiles) foreach (var path in untracked.Keys) sb.Append("?? ").Append(path).Append('\0');
        foreach (var (path, content) in index)
            if (!files.ContainsKey(path) || files[path] != content)
                if (!sb.ToString().Contains(path, StringComparison.Ordinal))
                    sb.Append("A  ").Append(path).Append('\0');
        return sb.ToString();
    }

    private ImmutableArray<string> IgnoredPaths()
    {
        if (!Directory.Exists(Source)) return [];
        var list = new List<string>();
        foreach (var path in Directory.EnumerateFiles(Source, "*", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(Source, path).Replace('\\', '/');
            if (IsIgnored(rel)) list.Add(rel);
        }
        return [.. list.Order(StringComparer.Ordinal)];
    }

    /// <summary>The folders the fixture's .gitignore names, at any depth.</summary>
    private static bool IsIgnored(string path) => path.Split('/')[..^1].Any(folder =>
        folder.ToLowerInvariant() is ".antiphon" or ".claude" or "obj" || folder.StartsWith("bin-", StringComparison.OrdinalIgnoreCase));

    private bool IsAncestor(string source, string observed)
    {
        if (source == observed) return true;
        var queue = new Queue<string>();
        queue.Enqueue(observed);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!seen.Add(cur)) continue;
            if (cur == source) return true;
            if (_objects.TryGetValue(cur, out var commit))
                foreach (var p in commit.Parents) queue.Enqueue(p);
        }
        return false;
    }

    private static bool IsOidRange(string range)
        => range.Split("..") is [var target, var source] && LooksOid(target) && LooksOid(source);

    /// <summary>
    /// Real git prints one merge commit reachable from the source and not from the target, or
    /// nothing. SeedCommit can supply merges for this walk.
    /// </summary>
    /// <summary>The source checkout's files as HEAD has them.</summary>
    private void SetHeadFiles(ImmutableDictionary<string, TrackedFile> tree)
    {
        _files.Clear();
        foreach (var (path, file) in tree) _files[path] = file.Content;
    }

    /// <summary>The commits of <paramref name="head"/> that <paramref name="upstream"/> lacks, "-" for a patch it has as another commit.</summary>
    private LandingGitResult Cherry(string upstream, string head)
    {
        if (!_objects.ContainsKey(upstream) || !_objects.ContainsKey(head)) return new(128, "", "git_exit_128") { WroteStandardError = true };
        var theirs = Only(upstream, head).Select(Patch).ToHashSet(StringComparer.Ordinal);
        return new(0, string.Concat(Only(head, upstream).Select(c => (theirs.Contains(Patch(c)) ? "- " : "+ ") + c.Sha + "\n")), "");

        List<Commit> Only(string tip, string without)
        {
            var found = new List<Commit>();
            for (var sha = tip; _objects.TryGetValue(sha, out var commit) && !IsAncestor(sha, without); sha = commit.Parents[0])
            {
                if (commit.Parents.Length > 1) throw new NotSupportedException("cherry over a merge commit is not modelled");
                found.Insert(0, commit);
                if (commit.Parents.Length == 0) break;
            }
            return found;
        }

        string Patch(Commit commit)
        {
            var before = commit.Parents.Length == 0 ? ImmutableDictionary<string, TrackedFile>.Empty : _objects[commit.Parents[0]].Tree;
            return string.Join('\0', before.Keys.Union(commit.Tree.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .Where(path => before.GetValueOrDefault(path) != commit.Tree.GetValueOrDefault(path))
                .Select(path => $"{path}\n{before.GetValueOrDefault(path)}\n{commit.Tree.GetValueOrDefault(path)}"));
        }
    }

    private LandingGitResult MergeScan(string range)
    {
        var ends = range.Split("..");
        var (target, source) = (ends[0], ends[1]);
        var queue = new Queue<string>();
        queue.Enqueue(source);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (!seen.Add(cur) || IsAncestor(cur, target) || !_objects.TryGetValue(cur, out var commit)) continue;
            if (commit.Parents.Length >= 2) return new(0, cur + "\n", "");
            foreach (var p in commit.Parents) queue.Enqueue(p);
        }
        return new(0, "", "");
    }

    private bool HasDirty(string repository)
    {
        var status = StatusOutput(IsSource(repository));
        return status.Length > 0;
    }

    private string HeadOf(string repository) => LandAt(repository) is { } tree ? tree.Head
        : IsSourceIndex(repository) ? _sourceHead : IsRemote(repository) ? _remoteTarget : _targetHead;

    private void SetHead(string repository, string sha)
    {
        if (IsSource(repository))
        {
            _sourceHead = sha;
            if (_sourceBranch.Length != 0) _refs[_sourceBranch] = sha;
            _worktrees[Source] = _worktrees[Source] with { Head = sha };
        }
        else
        {
            _targetHead = sha;
            _refs[_targetBranch] = sha;
            _worktrees[Repository] = _worktrees[Repository] with { Head = sha };
        }
    }

    /// <summary>Whether Git runs for this repository in the directory; anywhere else it answers for another one or not at all.</summary>
    private bool IsCheckout(string directory) => IsSourceIndex(directory) || IsRemote(directory) || PathsEqual(directory, CommonDir)
        || LandAt(directory) is not null || _worktrees.Keys.Any(path => PathsEqual(path, directory));

    private bool IsSource(string path) => PathsEqual(path, Source);
    private bool IsLand(string path) => LandAt(path) is not null;
    private bool IsLandPath(string path) => Path.GetFullPath(path).StartsWith(
        Path.Combine(Root, "trees", "land") + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private bool IsRemote(string path) => PathsEqual(path, Remote);
    private string WorktreePath(string repository) => IsSource(repository) ? Source : Repository;
    private string CurrentFingerprint() => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_endpoint)));

    private string NextOid()
    {
        _oid++;
        return _oid.ToString("x").PadLeft(40, '0');
    }
    private static bool LooksOid(string value) => value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);
    private static bool PathsEqual(string left, string right) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)),
        StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The constructor materialises a real temp tree, so every fixture owns one and must drop
    /// it; the per-test roots otherwise accumulate under %TEMP% forever (CARD-0475 review).
    /// </summary>
    public void Dispose()
    {
        DeleteRoot();
        if (UnknownCommands.Count != 0)
            throw new InvalidOperationException("The test passed over a question ControlledLandingGit cannot answer. Teach it the answer and "
                + "compare that with real Git in ControlledLandingGitContractTests: " + string.Join("; ", UnknownCommands));
    }

    private void DeleteRoot()
    {
        var full = Path.GetFullPath(Root);
        var temp = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(temp, StringComparison.OrdinalIgnoreCase)
            || !Path.GetFileName(full).StartsWith("antiphon-c475-", StringComparison.Ordinal)) return;
        try
        {
            foreach (var file in Directory.EnumerateFiles(full, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(full, true);
        }
        catch (DirectoryNotFoundException) { /* already gone */ }
        catch (IOException) { /* best effort */ }
    }

    /// <summary>Questions this model has no answer to. The product turns any exception of a cleanup into a refusal, so an
    /// unknown command could end as the very result a test expects; <see cref="Dispose"/> fails the test instead.</summary>
    public List<string> UnknownCommands { get; } = [];

    private InvalidOperationException Unsupported(IReadOnlyList<string> args) =>
        Unknown("unsupported controlled git command: " + string.Join(' ', args));

    private InvalidOperationException Unknown(string what)
    {
        lock (UnknownCommands) UnknownCommands.Add(what);
        return new(what);
    }

    private sealed record TrackedFile(string Mode, string Content);
    private sealed record Commit(string Sha, string[] Parents, ImmutableDictionary<string, TrackedFile> Tree);
    private sealed record Worktree(string Path, string Branch, string Head);
}

file static class RemoteSourceRetain
{
    public static void ShouldRetain(this string actual, string seed)
    {
        if (actual != seed)
            throw new InvalidOperationException("the pre-published fixture remote source must retain its exact original commit");
    }
}
