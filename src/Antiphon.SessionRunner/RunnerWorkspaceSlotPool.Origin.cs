using System.Text.RegularExpressions;
using Antiphon.GitInProcess;

namespace Antiphon.SessionRunner;

internal sealed record OriginRefreshFailure(string Kind, string Detail, bool Degraded = false);

public sealed partial class RunnerWorkspaceSlotPool
{
    private const int RefreshSeconds = 15;
    // Leave room for fetch's two-second SIGTERM grace and one exact lookup.
    private const int LookupSeconds = 4;
    private sealed record LiveHeads(string TaskTip, string PublishedTip);

    // Only a local Git diagnostic is authority. A remote's progress line, a bare ref name,
    // a list of locks or a path we would have to normalize is never an unlink request.
    [GeneratedRegex(@"^(?:fatal|error): (?:(?:cannot lock ref '[^'\r\n]+': )?Unable to create '(?<path>[^'\r\n]+\.lock)'|could not lock config file (?<path>[^\r\n]+\.lock)): File exists\.?\r?$",
        RegexOptions.Multiline | RegexOptions.NonBacktracking)]
    private static partial Regex ExistingLock();

    private async Task<OriginRefreshFailure?> RefreshOriginAsync(CancellationToken ct) =>
        (await RefreshOriginAsync(null, ct)).Failure;

    // A narrow proof never clears a failed full refresh. The caller may use these
    // tips only for this task's walk, never as a complete view of origin.
    private async Task<(OriginRefreshFailure? Failure, LiveHeads? Heads)> RefreshOriginAsync(
        string? taskBranch, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux() || _ledger.IsDirect || taskBranch == _service.PublishedBranch)
            taskBranch = null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(RefreshSeconds));
        try
        {
            await _repository.WaitAsync(budget.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return (await RecordOriginResultAsync(new("timeout",
                $"origin refresh failed (timeout) waiting for the repository lock ({RefreshSeconds}s)")), null);
        }
        using var lease = _activity?.EnterLease();
        try
        {
            var seconds = taskBranch is null ? RefreshSeconds : RefreshSeconds - LookupSeconds;
            using var fetch = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
            fetch.CancelAfter(TimeSpan.FromSeconds(seconds));
            var result = await FetchOriginAsync(seconds, fetch.Token);
            ct.ThrowIfCancellationRequested();
            LiveHeads? heads = null;
            if (taskBranch is not null && (result is { Kind: "timeout" }
                || result is { Kind: "git" } && _ledger.Read().LastOriginFailure is not null))
            {
                using var lookup = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                lookup.CancelAfter(TimeSpan.FromSeconds(LookupSeconds));
                var step = $"ls-remote ({LookupSeconds}s limit)";
                try
                {
                    heads = await ReadLiveHeadsAsync(taskBranch, lookup.Token);
                    lookup.Token.ThrowIfCancellationRequested();
                    step += heads is null ? " missing or inconsistent heads" : " limited to task and published heads";
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    heads = null;
                    step += " timeout";
                }
                catch (PhoneHomeAdmissionException ex)
                {
                    step += ex.Message.Contains("timed out.", StringComparison.Ordinal) ? " timeout" : " unavailable";
                }
                ct.ThrowIfCancellationRequested();
                result = result with { Detail = Bound(step + ". " + result.Detail) };
            }
            return (await RecordOriginResultAsync(result), heads);
        }
        finally { _repository.Release(); }
    }

    private async Task<LiveHeads?> ReadLiveHeadsAsync(string branch, CancellationToken ct)
    {
        await _service.VerifyPrimaryOriginAsync(ct);
        var task = "refs/heads/" + branch;
        var published = "refs/heads/" + _service.PublishedBranch;
        var reply = await SlotGitAsync(_service.PrimaryRepository, ct, "ls-remote", "--refs", "origin", task, published);
        if (reply.ExitCode != 0 || reply.Stdout.Split('\n') is not [var first, var second, ""])
            return null;
        if (first.EndsWith("\t" + published, StringComparison.Ordinal))
            (first, second) = (second, first);
        if (first.Split('\t') is not [var tip, var name] || name != task || !IsFullSha(tip)
            || second.Split('\t') is not [var reset, var target] || target != published || !IsFullSha(reset)
            || reset != await RemoteTipAsync(_service.PublishedBranch, ct))
            return null;
        return new(tip, reset);
    }

    private async Task<OriginRefreshFailure?> RecordOriginResultAsync(OriginRefreshFailure? failure)
    {
        if (failure is null && _ledger.Read().LastOriginFailure is null) return null;
        return await MutateAsync(state =>
        {
            if (failure is not null)
            {
                // Only a proved stale lock can raise the warning on the first failure.
                failure = failure with { Degraded = failure.Degraded || state.LastOriginFailure is not null };
                _logger?.LogWarning("Workspace origin refresh failed, degraded={Degraded}: {Detail}", failure.Degraded, failure.Detail);
            }
            state.LastOriginFailure = failure;
            return failure;
        });
    }

    private async Task<OriginRefreshFailure?> FetchOriginAsync(int seconds, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var fetch = await SlotGitAsync(_service.PrimaryRepository, ct, "fetch", "--atomic", "--prune",
                    "--no-tags", "origin", "+refs/heads/*:refs/remotes/origin/*");
                if (fetch.ExitCode == 0) return null;

                var error = fetch.Stderr;
                var matches = ExistingLock().Matches(error);
                if (matches.Count == 1)
                {
                    var path = matches[0].Groups["path"].Value;
                    var refusal = RemoveStaleLock(path, attempt == 0, out var stale, ct);
                    if (refusal is null) continue;
                    return Failure("lock", matches[0].Value + " Kept: " + refusal) with { Degraded = stale };
                }
                // "cannot lock ref ... is at X but expected Y" is a competing update, with no lock to heal.
                var kind = PushProbeOutcome.Classify(fetch.ExitCode, error) == PushProbeCategory.Unreachable ? "network" : "git";
                return Failure(kind, error);
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            return Failure("timeout", "git fetch timed out. " + ex.Message);
        }
        catch (PhoneHomeAdmissionException ex)
        {
            return Failure(ex.Message.Contains("timed out.", StringComparison.Ordinal) ? "timeout" : "git", ex.Message);
        }

        OriginRefreshFailure Failure(string kind, string message) =>
            new(kind, $"origin refresh failed ({kind}) git fetch ({seconds}s limit) " + RunnerGitProcess.FetchDiagnostic(message));
    }

    // Called only under _repository. Outside writers after admission are unsupported (CARD-2590).
    private string? RemoveStaleLock(string path, bool mayRemove, out bool stale, CancellationToken ct)
    {
        stale = false;
        var repository = _service.PrimaryRepository;
        var git = repository + "/.git";
        var age = Settings.StaleGitLockMinutes;
        if (!OperatingSystem.IsLinux() || age <= 0)
            return "privileged recovery unavailable";
        if (!path.StartsWith(git + "/", StringComparison.Ordinal) || path.Contains('\\') || path.Contains('\uFFFD'))
            return "not a repository lock";
        var name = path[(git.Length + 1)..];
        if (name is not ("index.lock" or "packed-refs.lock" or "config.lock" or "HEAD.lock")
            && !name.StartsWith("refs/remotes/origin/", StringComparison.Ordinal))
            return "unexpected lock name";

        try
        {
            if (Path.GetFullPath(path) != path || WorktreeMounts.Read(repository, ReadMounts).Refusal(git) is not null)
                return "ambiguous path or mount";
            var leaf = RunnerWorkspaceNoFollowDelete.ReadLinuxLeaf(path, ReadMountId, requireSingleLink: true);
            if (leaf.Kind != 0x8000 || _clock.GetUtcNow().UtcDateTime - leaf.ModifiedUtc <= TimeSpan.FromMinutes(age))
                return "not an old regular file";
            stale = true;
            if (!mayRemove) return "retry failed";
            if (_processes is not IWorkspaceHolderScan observer) return "privileged recovery unavailable";
            if (_activity is { TaskGitInFlight: true } or { WorktreeAddOrLandInFlight: true })
                return "runner Git active";

            // A transaction can close the lock descriptor before committing. Also check Git
            // working in the primary checkout and in the runner's linked worktrees.
            foreach (var root in new[] { path, repository, _service.WorktreeRoot })
            {
                var scan = observer.Scan(root, ct);
                if (!scan.Complete || scan.Observation is not { ExitCode: 0, TimedOut: false })
                    return "privileged holder scan incomplete";
                foreach (var holder in scan.Holders)
                {
                    if (root == path) return "live holder";
                    var executable = Path.GetFileName(holder.Argv0);
                    if (string.IsNullOrEmpty(executable) || executable == "git" || executable.StartsWith("git-", StringComparison.Ordinal))
                        return "Git active or process unknown";
                }
            }
            ct.ThrowIfCancellationRequested();
            RunnerWorkspaceNoFollowDelete.DeleteLinuxLeaf(path, leaf, ReadMountId);
            _logger?.LogWarning("Removed stale Git lock {LockPath} before retrying origin refresh", path);
            return null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return "timeout during lock custody checks";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return "lock custody unavailable (" + ex.GetType().Name + ")";
        }
    }
}
