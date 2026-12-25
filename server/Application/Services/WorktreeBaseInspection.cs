using Antiphon.GitApi;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;

namespace Antiphon.Server.Application.Services;

public sealed class WorktreeBaseInspectionLimitException(string reason) : Exception(reason)
{
    public string Reason { get; } = reason;
}

/// <summary>One monotonic deadline covers discovery, gate admission and every Git observation.</summary>
public sealed class WorktreeBaseInspection : IDisposable
{
    private readonly ILandingGit git;
    private readonly string repository;
    private readonly CancellationToken caller;
    private readonly TimeProvider _clock;
    private readonly GitProcessGate _gate;
    private readonly long _started;
    private readonly TimeSpan _limit;
    private readonly CancellationTokenSource _deadline;
    private readonly CancellationTokenSource _budget;
    private readonly int _maxCommands;
    private readonly Dictionary<string, string> _commons = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _commits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _checkouts = new(StringComparer.Ordinal);
    private bool _worktreesListed;
    public int Commands { get; private set; }
    public int MaxCandidates { get; }
    public int MaxInventoryRows { get; }
    public CancellationToken Token => _budget.Token;
    public TimeSpan Elapsed => _clock.GetElapsedTime(_started);
    public TimeSpan Remaining => _limit - Elapsed;
    public string CommandKind { get; private set; } = "inventory";

    public async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read)
    {
        CheckDeadline();
        try
        {
            var value = await read(Token);
            CheckDeadline();
            return value;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new WorktreeBaseInspectionLimitException("inspection_timeout"); }
    }

    public WorktreeBaseInspection(ILandingGit git, string repository, GitSettings settings,
        TimeProvider clock, GitProcessGate gate, CancellationToken caller)
    {
        this.git = git;
        this.repository = repository;
        this.caller = caller;
        _clock = clock;
        _gate = gate;
        _started = clock.GetTimestamp();
        _limit = TimeSpan.FromSeconds(Math.Max(1, settings.WorktreeBaseInspectionTimeoutSeconds));
        _deadline = new CancellationTokenSource(_limit, clock);
        _budget = CancellationTokenSource.CreateLinkedTokenSource(caller, _deadline.Token);
        _maxCommands = Math.Max(1, settings.WorktreeBaseMaxGitCommands);
        MaxCandidates = Math.Max(1, settings.WorktreeBaseMaxCandidates);
        MaxInventoryRows = Math.Max(MaxCandidates, settings.WorktreeBaseMaxInventoryRows);
    }

    public void CheckDeadline()
    {
        caller.ThrowIfCancellationRequested();
        if (_clock.GetElapsedTime(_started) >= _limit || _deadline.IsCancellationRequested)
            throw new WorktreeBaseInspectionLimitException("inspection_timeout");
    }

    public async Task<LandingGitResult> RunAsync(string repo, params string[] args)
    {
        CheckDeadline();
        if (Commands >= _maxCommands) throw new WorktreeBaseInspectionLimitException("git_command_limit");
        try
        {
            using var admission = await _gate.EnterAsync(_budget.Token);
            CheckDeadline();
            Commands++;
            CommandKind = args[0] switch
            {
                "for-each-ref" => "branch-inventory", "rev-parse" => "identity", "merge-base" => "ancestry",
                "rev-list" => "history-shape", "cherry" => "patch-containment", "log" => "description",
                "worktree" => "checkout-inventory", "status" => "checkout-state", _ => "other",
            };
            var result = await git.RunAsync(repo, args, _budget.Token);
            CheckDeadline();
            return result;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new WorktreeBaseInspectionLimitException("inspection_timeout"); }
    }

    /// <summary>
    /// A question asked of an <see cref="IGitRepository"/> (answered in process or by git, which the inspection does not
    /// see): one admission against the deadline, and <paramref name="gitCost"/> commands (what its git answer runs) against
    /// the command budget whichever way it is answered, so the budget still bounds the git children a fallback can start.
    /// </summary>
    private async Task<T> AskAsync<T>(string kind, int gitCost, Func<CancellationToken, Task<T>> question)
    {
        CheckDeadline();
        if (Commands + gitCost > _maxCommands) throw new WorktreeBaseInspectionLimitException("git_command_limit");
        try
        {
            using var admission = await _gate.EnterAsync(_budget.Token);
            CheckDeadline();
            Commands += gitCost;
            CommandKind = kind;
            var answer = await question(_budget.Token);
            CheckDeadline();
            return answer;
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new WorktreeBaseInspectionLimitException("inspection_timeout"); }
    }

    public async Task<string> CommonAsync(string repo)
    {
        if (_commons.TryGetValue(repo, out var cached)) return cached;
        var common = await AskAsync("identity", 1, token => git.Open(repo).CommonDirectoryAsync(token));
        string canonical;
        try
        {
            canonical = await git.CanonicalDirectoryAsync(common, _budget.Token);
            CheckDeadline();
        }
        catch (OperationCanceledException) when (!caller.IsCancellationRequested)
        { throw new WorktreeBaseInspectionLimitException("inspection_timeout"); }
        return _commons[repo] = canonical;
    }

    public async Task<string?> CommitAsync(string reference)
    {
        if (_commits.TryGetValue(reference, out var cached)) return cached;
        return _commits[reference] = await AskAsync("identity", 1,
            token => git.Open(repository).ResolveCommitAsync(reference, token));
    }

    public Task<Dictionary<string, string>> BranchCommitsAsync(string[] branches) =>
        ReadBranchesAsync(branches, null);

    public Task<Dictionary<string, string>> MergedBranchesAsync(string target, string[] branches) =>
        ReadBranchesAsync(branches, target);

    /// <summary>CARD-1640. The local remote-tracking tips (refs/remotes/origin/&lt;branch&gt;); never a network read.</summary>
    public Task<Dictionary<string, string>> RemoteBranchCommitsAsync(string[] branches) =>
        ReadBranchesAsync(branches, null, "refs/remotes/origin/");

    private async Task<Dictionary<string, string>> ReadBranchesAsync(string[] branches, string? target,
        string prefix = "refs/heads/")
    {
        var refs = branches.Select(b => prefix + b).ToHashSet(StringComparer.Ordinal);
        if (refs.Count == 0) return new Dictionary<string, string>(StringComparer.Ordinal);
        var tips = await AskAsync("branch-inventory", 1, token => git.Open(repository).RefTipsAsync(refs, target, token));
        return tips.ToDictionary(t => t.Key[prefix.Length..], t => t.Value, StringComparer.Ordinal);
    }

    public async Task<bool> AncestorAsync(string ancestor, string descendant)
    {
        try { return await AskAsync("ancestry", 1, token => git.Open(repository).IsAncestorAsync(ancestor, descendant, token)); }
        catch (GitCommandException) { throw new WorktreeBaseInspectionLimitException("git_inspection_error"); }
    }

    public async Task<DelegationWorktreeService.CommitContainment> ContainsAsync(string source, string target)
    {
        bool ancestor;
        try { ancestor = await AskAsync("ancestry", 1, token => git.Open(repository).IsAncestorAsync(source, target, token)); }
        catch (GitCommandException) { return DelegationWorktreeService.CommitContainment.Unknown; }
        return ancestor ? DelegationWorktreeService.CommitContainment.Contained : await ContainsUnmergedAsync(source, target);
    }

    public async Task<DelegationWorktreeService.CommitContainment> ContainsUnmergedAsync(string source, string target) =>
        await AskAsync("patch-containment", 2, token => git.Open(repository).ContainsUnmergedAsync(target, source, token)) switch
        {
            GitContainment.Contained => DelegationWorktreeService.CommitContainment.Contained,
            GitContainment.NotContained => DelegationWorktreeService.CommitContainment.NotContained,
            _ => DelegationWorktreeService.CommitContainment.Unknown,
        };

    public async Task<bool> CheckoutSafeAsync(string branch)
    {
        if (!_worktreesListed)
        {
            foreach (var worktree in await AskAsync("checkout-inventory", 1, token => git.Open(repository).WorktreesAsync(token)))
                if (worktree.Branch is { } name && name.StartsWith("refs/heads/", StringComparison.Ordinal))
                    _checkouts[name[11..]] = worktree.Path;
            _worktreesListed = true;
        }
        var path = _checkouts.GetValueOrDefault(branch);
        if (path is null) return true;
        if (!Directory.Exists(path)) return false;
        if (!await AskAsync("checkout-state", 1, token => git.Open(path).IsCleanAsync(token))) return false;
        return !await AskAsync("checkout-state", 3, token => git.Open(path).OperationInProgressAsync(token));
    }

    public void Dispose()
    {
        _budget.Dispose();
        _deadline.Dispose();
    }
}
