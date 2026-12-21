using System.Security.Cryptography;
using System.Text;
using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>
/// Strict publication for task-owned mirrors and read-only final source verification.
/// Legacy workspacePublishV1 keeps its old semantics.
/// </summary>
public sealed class RunnerWorkspaceParkService
{
    private readonly RunnerWorkspaceService? _workspace;
    public RunnerWorkspaceParkService(RunnerWorkspaceService workspace) => _workspace = workspace;

    /// <summary>CARD-1818. The workspace this park service pushes through.</summary>
    internal RunnerWorkspaceService? Workspace => _workspace;
    // Local verification has no configured repository/root: the runtime supplies its own checkout.
    public RunnerWorkspaceParkService() { }
    internal Func<System.Diagnostics.ProcessStartInfo, System.Diagnostics.Process?> StartProcess { get; init; } =
        System.Diagnostics.Process.Start;
    private Task<(int ExitCode, string Stdout, string Stderr)> GitAsync(
        string path, CancellationToken ct, params string[] args) => _workspace is { } workspace
        ? workspace.GitAsync(path, ct, args)
        : RunnerWorkspaceService.RunGitAsync(path, StartProcess, TimeSpan.FromSeconds(60), ct, args);

    // I/O barriers only: tests may change the real repository or cancel an actual operation.
    internal Func<WorkspaceParkBoundary, CancellationToken, Task>? BoundaryAsync { get; init; }

    public Task<WorkspaceParkResult> PrepareAsync(WorkspaceParkRequest request, CancellationToken ct) =>
        ExecuteAsync(request, null, ct);

    /// <summary>Read-only fresh proof. A stale receipt cannot trigger another push.</summary>
    public Task<WorkspaceParkResult> VerifyAsync(WorkspaceParkReceipt receipt, CancellationToken ct) =>
        ExecuteAsync(receipt.Request, receipt, ct);

    // Final-target resolution; a test stands in for a checkout that changes or stops resolving between checks.
    internal Func<string, string?> ResolveFinal { get; init; } = RunnerWorkspaceService.TryResolveFinal;

    internal static bool IsSessionCheckout(string path, string? checkout) =>
        SessionCheckoutTarget(path, checkout, RunnerWorkspaceService.TryResolveFinal) is not null;

    /// <summary>The resolved session checkout, or null when <paramref name="path"/> is not it.</summary>
    internal static string? SessionCheckoutTarget(string path, string? checkout, Func<string, string?> resolveFinal) =>
        !string.IsNullOrWhiteSpace(checkout)
        && resolveFinal(path) is { } target
        && Directory.Exists(target) && RunnerWorkspaceService.PathsEqual(target, checkout) ? target : null;

    internal async Task<WorkspaceRepositoryIdentityResult> ReadIdentityAsync(
        WorkspaceRepositoryIdentityRequest request, string? checkout, CancellationToken ct)
    {
        WorkspaceRepositoryIdentityResult HeldIdentity(string reason) => new(WorkspaceRepositoryIdentityOutcome.Held, reason);
        WorkspaceRepositoryIdentityResult UnknownIdentity() => new(WorkspaceRepositoryIdentityOutcome.Unknown, "identity_inspection_unavailable");
        try
        {
            // Git runs only in the checkout this check admitted; it is never re-resolved in between.
            if (SessionCheckoutTarget(request.Path, checkout, ResolveFinal) is not { } path) return HeldIdentity("identity_path_unowned");
            var read = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
            if (read.ExitCode != 0 || RunnerWorkspaceService.TryResolveFinal(read.Stdout.Trim()) is not { } common)
                return UnknownIdentity();
            if (_workspace?.IsOwnedCommonDirectory(common) != true) return HeldIdentity("identity_repository_unowned");
            var top = await GitAsync(path, ct, "rev-parse", "--show-toplevel");
            var head = await GitAsync(path, ct, "rev-parse", "--verify", "HEAD^{commit}");
            var fullRef = await GitAsync(path, ct, "symbolic-ref", "-q", "HEAD");
            var endpoint = await ReadEndpointAsync(path, null, ct);
            if (top.ExitCode != 0 || head.ExitCode != 0 || !IsObjectId(head.Stdout.Trim())
                || fullRef.ExitCode != 0 || !fullRef.Stdout.Trim().StartsWith("refs/heads/", StringComparison.Ordinal)
                || endpoint.Failure is not null
                || !RepositoryCloneSource.TryNormalize(endpoint.Url, out var endpointRepository)) return UnknownIdentity();
            if (!RunnerWorkspaceService.PathsEqual(top.Stdout.Trim(), path)
                || SessionCheckoutTarget(request.Path, checkout, ResolveFinal) is null) return HeldIdentity("identity_path_unowned");
            await AtBoundaryAsync(WorkspaceParkBoundary.AfterIdentityRead, ct);
            return new(WorkspaceRepositoryIdentityOutcome.Read, "identity_read", new(
                RepositoryIdentity(common), Fingerprint(endpoint.Url!), endpointRepository,
                head.Stdout.Trim(), fullRef.Stdout.Trim(), request.ExpectedRunnerStoreId,
                SessionGeneration.Normalize(request.ExpectedAcceptedStartedAt)));
        }
        catch (Exception ex) when (ex is OperationCanceledException or PhoneHomeAdmissionException
            or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return UnknownIdentity(); }
    }

    /// <summary>Desktop Worktree/Shared/ReadOnly proofs. Always read-only and checkout-bound.</summary>
    internal async Task<WorkspaceParkResult> VerifySessionCheckoutAsync(
        WorkspaceParkReceipt receipt, string? checkout, CancellationToken ct)
    {
        try
        {
            if (!receipt.HasConsistentSourceMode) return Held("park_invalid_source_mode");
            var request = receipt.Request;
            var binding = request.Binding;
            if (!ValidBinding(binding, requireEndpoint: receipt.SourceMode == WorkspaceParkSourceMode.Published)
                || !IsObjectId(binding.BaselineSha) || !IsObjectId(receipt.SourceSha)
                || !binding.FullRef.StartsWith("refs/heads/", StringComparison.Ordinal)) return Held("park_invalid_binding");
            if (SessionCheckoutTarget(request.Path, checkout, ResolveFinal) is not { } path) return Held("park_path_unowned");
            var ownership = await InspectRepositoryAsync(path, binding.RepositoryIdentity, ct, requireOwned: false);
            if (ownership.Failure is { } failure) return failure;
            var before = await InspectSourceAsync(path, binding, ct);
            if (before.Failure is { } sourceFailure) return sourceFailure;
            if (receipt.ReceiptId == Guid.Empty || !receipt.Clean || !receipt.DescendsFromBaseline
                || before.Sha != receipt.SourceSha) return Held("park_source_changed");
            if (receipt.SourceMode == WorkspaceParkSourceMode.NoSourceChanges)
            {
                if (before.Sha != binding.BaselineSha) return Held("park_baseline_changed");
            }
            else
            {
                if (receipt.RemoteSha != before.Sha) return Held("park_source_changed");
                var ancestry = await GitAsync(path, ct, "merge-base", "--is-ancestor", binding.BaselineSha, before.Sha!);
                if (AncestryDecision(ancestry.ExitCode, "park_baseline_diverged") is { } baselineFailure) return baselineFailure;
                var endpoint = await ReadEndpointAsync(path, binding.EndpointFingerprint, ct);
                if (endpoint.Failure is { } endpointFailure) return endpointFailure;
                var remote = await ReadExactRefAsync(path, endpoint.Url!, binding.FullRef, ct);
                if (remote.Failure is { } remoteFailure) return remoteFailure;
                if (remote.Sha != before.Sha) return Held("park_publish_unconfirmed");
                var finalEndpoint = await ReadEndpointAsync(path, binding.EndpointFingerprint, ct);
                if (finalEndpoint.Failure is { } finalEndpointFailure) return finalEndpointFailure;
            }
            if (SessionCheckoutTarget(request.Path, checkout, ResolveFinal) is null) return Held("park_path_unowned");
            var finalOwnership = await InspectRepositoryAsync(path, binding.RepositoryIdentity, ct, requireOwned: false);
            if (finalOwnership.Failure is { } changedOwnership) return changedOwnership;
            var after = await InspectSourceAsync(path, binding, ct);
            if (after.Failure is { } afterFailure) return afterFailure;
            return after.Sha == before.Sha ? new(WorkspaceParkOutcome.Published, "park_verified", receipt)
                : Held("park_source_changed");
        }
        catch (Exception ex) when (ex is OperationCanceledException or PhoneHomeAdmissionException
            or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return Unknown(); }
    }

    private async Task<WorkspaceParkResult> ExecuteAsync(
        WorkspaceParkRequest request, WorkspaceParkReceipt? receipt, CancellationToken ct)
    {
        var pushing = false;
        try
        {
            if (receipt is not null && (!receipt.HasConsistentSourceMode
                || receipt.SourceMode != WorkspaceParkSourceMode.Published)) return Held("park_invalid_source_mode");
            if (ValidateLexicalTarget(request) is { } lexical) return Held(lexical);
            if (!ValidBinding(request.Binding)) return Held("park_invalid_binding");
            if (ResolveTarget(request.Path) is not { } path) return Held("park_root_changed");

            var ownership = await InspectRepositoryAsync(path, request.Binding.RepositoryIdentity, ct);
            if (ownership.Failure is { } ownershipFailure) return ownershipFailure;
            var common = ownership.Common!;

            // Same common-directory file lease convention as RepositoryMutationLease. A busy
            // repository is a retryable hold, never an invitation to push outside the lease.
            var leaseDirectory = Path.Combine(common, "antiphon");
            Directory.CreateDirectory(leaseDirectory);
            FileStream lease;
            try
            {
                lease = new FileStream(Path.Combine(leaseDirectory, "landing.lock"),
                    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) { return Held("park_repository_lease_busy"); }
            await using var ownedLease = lease;
            ct.ThrowIfCancellationRequested();

            var before = await InspectSourceAsync(path, request.Binding, ct);
            if (before.Failure is { } sourceFailure) return sourceFailure;
            var tip = before.Sha!;
            if (receipt is not null && (receipt.ReceiptId == Guid.Empty || !receipt.Clean
                || !receipt.DescendsFromBaseline || receipt.SourceSha != tip || receipt.RemoteSha != tip))
                return Held("park_source_changed");
            var ancestry = await GitAsync(path, ct, "merge-base", "--is-ancestor",
                request.Binding.BaselineSha, tip);
            if (AncestryDecision(ancestry.ExitCode, "park_baseline_diverged") is { } baselineFailure)
                return baselineFailure;

            var endpoint = await ReadEndpointAsync(path, request.Binding.EndpointFingerprint, ct);
            if (endpoint.Failure is { } endpointFailure) return endpointFailure;
            // A receipt only verifies: it never pushes, and the final observation below is its whole remote check.
            // Without one the push goes first, with no earlier remote read: a captured SHA, one owned ref and no
            // force, so Git's own fast-forward check refuses a remote that is not an ancestor, and an equal remote
            // is "up to date". Only a refused push reads the remote, to name why.
            string? remoteBefore = null;
            if (receipt is null)
            {
                await AtBoundaryAsync(WorkspaceParkBoundary.BeforePush, ct);
                pushing = true;
                using var pushBudget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                pushBudget.CancelAfter(TimeSpan.FromSeconds(60));
                var push = await GitAsync(path, pushBudget.Token, "push", "--porcelain", "--no-follow-tags",
                    "--recurse-submodules=no", "--", endpoint.Url!, tip + ":" + request.Binding.FullRef);
                pushing = false;
                // A failed push is never publication, even if the remote is found at the tip (G-23): an up-to-date
                // push with write access succeeds without updating anything, so only a transient failure lands here.
                if (push.ExitCode != 0) return await PushRefusalAsync(path, endpoint.Url!, request.Binding.FullRef, tip, ct);
                remoteBefore = await PushedFromAsync(path, push.Stdout, request.Binding.FullRef, tip, ct);
                await AtBoundaryAsync(WorkspaceParkBoundary.AfterPush, ct);
            }

            // Every publication and every verification ends on one fresh exact observation of the remote ref.
            await AtBoundaryAsync(WorkspaceParkBoundary.BeforeFinalObservation, ct);
            var finalEndpoint = await ReadEndpointAsync(path, request.Binding.EndpointFingerprint, ct);
            if (finalEndpoint.Failure is { } finalEndpointFailure) return finalEndpointFailure;
            var remoteAfter = await ReadExactRefAsync(path, finalEndpoint.Url!, request.Binding.FullRef, ct);
            if (remoteAfter.Failure is { } finalReadFailure) return finalReadFailure;
            if (remoteAfter.Sha != tip) return Held("park_publish_unconfirmed");
            await AtBoundaryAsync(WorkspaceParkBoundary.AfterFinalObservation, ct);

            if (ResolveTarget(request.Path) != path) return Held("park_root_changed");
            var finalOwnership = await InspectRepositoryAsync(path, request.Binding.RepositoryIdentity, ct);
            if (finalOwnership.Failure is { } finalOwnershipFailure) return finalOwnershipFailure;
            if (!RunnerWorkspaceService.PathsEqual(common, finalOwnership.Common!)) return Held("park_repository_changed");
            var after = await InspectSourceAsync(path, request.Binding, ct);
            if (after.Failure is { } afterFailure) return afterFailure;
            if (after.Sha != tip) return Held("park_source_changed");
            var lastEndpoint = await ReadEndpointAsync(path, request.Binding.EndpointFingerprint, ct);
            if (lastEndpoint.Failure is { } lastEndpointFailure) return lastEndpointFailure;

            return new(WorkspaceParkOutcome.Published, "park_published", receipt ?? new(
                Guid.NewGuid(), request, tip, remoteAfter.Sha!, remoteBefore,
                Clean: true, DescendsFromBaseline: true, DateTimeOffset.UtcNow));
        }
        catch (OperationCanceledException)
        {
            // Cancellation is uncertain publication, including a push whose ACK was lost.
            return pushing ? Held("park_push_rejected") : Unknown();
        }
        catch (Exception ex) when (ex is PhoneHomeAdmissionException or IOException
            or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Do not copy Git stderr, remote URLs or filesystem paths into a receipt/refusal.
            return pushing ? Held("park_push_rejected") : Unknown();
        }
    }

    internal string? ValidateLexicalTarget(WorkspaceParkRequest request)
    {
        if (!_workspace!.IsUnderRoot(request.Path)) return "park_path_unowned";
        var name = "task-" + request.Binding.TaskId.ToString("N")[..8];
        if (Path.GetFileName(request.Path.TrimEnd('/', '\\')) != name
            || (!request.Binding.FullRef.StartsWith("refs/heads/", StringComparison.Ordinal) || !DelegateBranchName.IsOwned(request.Binding.FullRef, request.Binding.TaskId))
            || !IsObjectId(request.Binding.BaselineSha)) return "park_invalid_target";
        return null;
    }

    private string? ResolveTarget(string path)
    {
        var resolved = RunnerWorkspaceService.TryResolveFinal(path);
        var root = RunnerWorkspaceService.TryResolveFinal(_workspace!.WorktreeRoot);
        return resolved is not null && root is not null && Directory.Exists(resolved)
            && RunnerWorkspaceService.IsInside(resolved, root)
            && RunnerWorkspaceService.PathsEqual(Path.GetDirectoryName(resolved)!, root)
            ? resolved : null;
    }

    private async Task<(string? Common, WorkspaceParkResult? Failure)> InspectRepositoryAsync(
        string path, string expectedIdentity, CancellationToken ct, bool requireOwned = true)
    {
        var read = await GitAsync(path, ct, "rev-parse", "--path-format=absolute", "--git-common-dir");
        if (read.ExitCode != 0) return (null, Unknown());
        var common = RunnerWorkspaceService.TryResolveFinal(read.Stdout.Trim());
        if (common is null) return (null, Unknown());
        if (requireOwned && !_workspace!.IsOwnedCommonDirectory(common)) return (null, Held("park_repository_unowned"));
        if (RepositoryIdentity(common) != expectedIdentity) return (null, Held("park_repository_changed"));
        return (common, null);
    }

    internal Task<(string? Sha, WorkspaceParkResult? Failure)> InspectSourceAsync(
        string path, WorkspaceParkBinding binding, CancellationToken ct) =>
        InspectSourceAsync(path, binding.FullRef, GitAsync, ct);

    internal delegate Task<(int ExitCode, string Stdout, string Stderr)> SourceRead(
        string path, CancellationToken ct, params string[] args);

    internal static async Task<(string? Sha, WorkspaceParkResult? Failure)> InspectSourceAsync(
        string path, string fullRef, SourceRead read, CancellationToken ct)
    {
        var symbolic = await read(path, ct, "symbolic-ref", "-q", "HEAD");
        if (symbolic.ExitCode == 1) return (null, Held("park_not_on_branch"));
        if (symbolic.ExitCode != 0) return (null, Unknown());
        if (symbolic.Stdout.Trim() != fullRef) return (null, Held("park_not_on_branch"));
        var top = await read(path, ct, "rev-parse", "--show-toplevel");
        if (top.ExitCode != 0) return (null, Unknown());
        if (!RunnerWorkspaceService.PathsEqual(top.Stdout.Trim(), path))
            return (null, Held("park_path_unowned"));
        var gitDir = await read(path, ct, "rev-parse", "--path-format=absolute", "--git-dir");
        if (gitDir.ExitCode != 0) return (null, Unknown());
        if (HasActiveSequencer(gitDir.Stdout.Trim())) return (null, Held("park_sequencer_active"));
        var head = await read(path, ct, "rev-parse", "--verify", "HEAD^{commit}");
        var status = await read(path, ct, "status", "--porcelain=v1", "-z",
            "--untracked-files=all", "--ignore-submodules=none");
        if (head.ExitCode != 0 || !IsObjectId(head.Stdout.Trim()) || status.ExitCode != 0)
            return (null, Unknown());
        if (status.Stdout.Length != 0) return (null, Held("park_dirty"));
        // Sparse/assume-unchanged index flags can hide modified tracked source from status.
        var flags = await read(path, ct, "ls-files", "-v", "-z");
        if (flags.ExitCode != 0) return (null, Unknown());
        if (flags.Stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Any(line => line[0] == 'S' || char.IsLower(line[0])))
            return (null, Held("park_index_unverifiable"));
        return (head.Stdout.Trim(), null);
    }

    private static bool HasActiveSequencer(string directory) =>
        new[] { "rebase-merge", "rebase-apply", "sequencer", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD" }
            .Any(name => Directory.Exists(Path.Combine(directory, name)) || File.Exists(Path.Combine(directory, name)));

    /// <summary>
    /// Why a park push failed, read only after the failure: a remote branch that is not an ancestor of the tip
    /// (including one whose commit this repository does not have, as a foreign writer's would be) is
    /// <c>park_remote_not_ancestor</c>, an unreadable remote or ancestry is unknown, anything else
    /// <c>park_push_rejected</c>.
    /// </summary>
    private async Task<WorkspaceParkResult> PushRefusalAsync(string path, string endpoint, string fullRef, string tip, CancellationToken ct)
    {
        var remote = await ReadExactRefAsync(path, endpoint, fullRef, ct);
        if (remote.Failure is { } readFailure) return readFailure;
        if (remote.Sha is { } sha && sha != tip)
        {
            // The mirror is never shallow, so a commit it lacks is no ancestor of the tip. In a blobless partial clone
            // a missing commit is lazily fetched first; it then exists, and merge-base names the relation instead.
            var present = await GitAsync(path, ct, "cat-file", "-e", sha);
            if (present.ExitCode == 1) return Held("park_remote_not_ancestor");
            if (present.ExitCode != 0) return Unknown();
            var forward = await GitAsync(path, ct, "merge-base", "--is-ancestor", sha, tip);
            if (AncestryDecision(forward.ExitCode, "park_remote_not_ancestor") is { } remoteFailure) return remoteFailure;
        }
        return Held("park_push_rejected");
    }

    /// <summary>
    /// The remote branch before an accepted push, from the push's own porcelain line for <paramref name="fullRef"/>:
    /// <c>*</c> (new branch) is null, <c>=</c> (up to date) is the tip, a fast-forward's <c>old..new</c> names the old
    /// tip, abbreviated, and is resolved here (it is an ancestor of the tip, so this repository has it). Informational
    /// on the receipt: the final exact observation, not this, proves publication, so an output this cannot read
    /// records null.
    /// </summary>
    private async Task<string?> PushedFromAsync(string path, string porcelain, string fullRef, string tip, CancellationToken ct)
    {
        foreach (var line in porcelain.Split('\n'))
        {
            var fields = line.TrimEnd('\r').Split('\t');
            if (fields.Length < 3 || fields[0].Length != 1 || !fields[1].EndsWith(":" + fullRef, StringComparison.Ordinal)) continue;
            if (fields[0] == "=") return tip;
            if (fields[0] != " " || fields[2].Split("..") is not [var old, _] || old.Length < 4) return null;
            if (IsObjectId(old)) return old;
            var resolved = await GitAsync(path, ct, "rev-parse", "--verify", "--quiet", old + "^{commit}");
            var full = resolved.Stdout.Trim();
            return resolved.ExitCode == 0 && IsObjectId(full) ? full : null;
        }
        return null;
    }

    internal static WorkspaceParkResult? AncestryDecision(int exitCode, string refusal) =>
        exitCode switch { 0 => null, 1 => Held(refusal), _ => Unknown() };

    private async Task<(string? Url, WorkspaceParkResult? Failure)> ReadEndpointAsync(
        string path, string? expectedFingerprint, CancellationToken ct)
    {
        // Observe the publication endpoint, including pushurl and URL rewrites, just as the
        // server's TaskProgressGit does. Never substitute the fetch/tracking endpoint.
        var result = await GitAsync(path, ct, "remote", "get-url", "--push", "--all", "origin");
        if (result.ExitCode != 0) return (null, Unknown());
        var urls = result.Stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (urls.Length != 1 || string.IsNullOrWhiteSpace(urls[0]) || urls[0].StartsWith('-'))
            return (null, Unknown());
        if (expectedFingerprint is not null && Fingerprint(urls[0]) != expectedFingerprint) return (null, Held("park_endpoint_changed"));
        return (urls[0], null);
    }

    private async Task<(string? Sha, WorkspaceParkResult? Failure)> ReadExactRefAsync(
        string path, string endpoint, string fullRef, CancellationToken ct)
    {
        var result = await GitAsync(path, ct, "ls-remote", "--refs", "--exit-code", "--", endpoint, fullRef);
        if (result.ExitCode == 2 && string.IsNullOrWhiteSpace(result.Stdout)) return (null, null);
        if (result.ExitCode != 0) return (null, Unknown());
        var lines = result.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var fields = lines.Length == 1 ? lines[0].TrimEnd('\r').Split('\t') : [];
        if (fields.Length != 2 || fields[1] != fullRef || !IsObjectId(fields[0])) return (null, Unknown());
        return (fields[0], null);
    }

    // Canonical common-directory identity is shared by all mirrors of this repository.
    internal static string RepositoryIdentity(string commonDirectory) => Fingerprint(
        OperatingSystem.IsWindows() ? Path.GetFullPath(commonDirectory).ToUpperInvariant() : Path.GetFullPath(commonDirectory));
    internal static string Fingerprint(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    private static bool IsObjectId(string? value) => value is { Length: 40 or 64 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static bool ValidBinding(WorkspaceParkBinding b, bool requireEndpoint = true) => b.ParkId != Guid.Empty
        && b.ActionId != Guid.Empty && b.TaskId != Guid.Empty && b.Attempt > 0
        && b.BlockEventId != Guid.Empty && b.AgentId != Guid.Empty && !string.IsNullOrWhiteSpace(b.RunnerId)
        && b.RunnerStoreId != Guid.Empty && b.SessionId != Guid.Empty && b.AcceptedStartedAt != default
        && b.TaskConcurrencyToken != Guid.Empty && !string.IsNullOrWhiteSpace(b.ReportDigest)
        && !string.IsNullOrWhiteSpace(b.RepositoryIdentity) && (!requireEndpoint || !string.IsNullOrWhiteSpace(b.EndpointFingerprint));
    private Task AtBoundaryAsync(WorkspaceParkBoundary boundary, CancellationToken ct) =>
        BoundaryAsync?.Invoke(boundary, ct) ?? Task.CompletedTask;
    private static WorkspaceParkResult Held(string reason) => new(WorkspaceParkOutcome.Held, reason);
    private static WorkspaceParkResult Unknown() => new(WorkspaceParkOutcome.Unknown, "park_inspection_unavailable");
}

internal enum WorkspaceParkBoundary { BeforePush, AfterPush, BeforeFinalObservation, AfterFinalObservation, AfterIdentityRead }
