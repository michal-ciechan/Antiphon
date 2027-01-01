using Antiphon.GitApi;
using Antiphon.GitInProcess;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using Antiphon.SessionRunner;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Infrastructure.Git;

public class LandingGit : ILandingGit
{
    /// <summary>Budget for every git command that does not pass <see cref="LandingGitRunOptions.Budget"/>.</summary>
    public static readonly TimeSpan DefaultBudget = TimeSpan.FromMinutes(5);

    /// <summary>After the budget fires, the kill and the redirected-stream drain may continue only this long.
    /// A descendant that survives <c>Kill(entireProcessTree: true)</c> and still holds a pipe must not
    /// stretch the operation out to that descendant's own lifetime.</summary>
    internal static readonly TimeSpan KillDrainGrace = TimeSpan.FromSeconds(2);

    /// <summary>The abandoned-root handoff waits at most this long for the owned handle to exit.
    /// Past the bound the journal stays and the pool thread is released.</summary>
    internal static readonly TimeSpan AbandonedRootExitBound = TimeSpan.FromSeconds(30);

    /// <summary>
    /// CARD-0824 S4a round 3 Review B-1: a caller's live switch for one call, read after this class's own last await
    /// before a destructive step (a mutating child's start, the administrative entry's move). A non-null answer
    /// refuses that step before anything changes. Ambient so every override that calls base still reaches it.
    /// </summary>
    private static readonly AsyncLocal<Func<CancellationToken, Task<string?>>?> DestructiveGate = new();

    internal static IDisposable GateDestructiveStep(Func<CancellationToken, Task<string?>> gate)
    {
        var previous = DestructiveGate.Value;
        DestructiveGate.Value = gate;
        return new GateScope(previous);
    }

    private sealed class GateScope(Func<CancellationToken, Task<string?>>? previous) : IDisposable
    {
        public void Dispose() => DestructiveGate.Value = previous;
    }

    private static Task<string?> DestructiveRefusalAsync(CancellationToken ct) =>
        DestructiveGate.Value is { } gate ? gate(ct) : Task.FromResult<string?>(null);

    private readonly ICardFileBoardLookup? _cardFiles;
    private readonly string? _pushCredentialTokenFile;
    private readonly string? _pushCredentialPolicyPath;
    private readonly string? _identityFile;

    public LandingGit(ICardFileBoardLookup? cardFiles = null, IOptions<GitSettings>? git = null)
    {
        _cardFiles = cardFiles;
        _pushCredentialTokenFile = git?.Value.PushCredentialTokenFile;
        _pushCredentialPolicyPath = git?.Value.PushCredentialPolicyPath;
        var identity = git?.Value.IdentityFile?.Trim();
        _identityFile = string.IsNullOrEmpty(identity) ? null : identity;
    }

    /// <summary>
    /// CARD-1776. A configured Linux server refuses a remote command before git starts when the
    /// mounted token or allow-list is absent. Unconfigured (both paths empty) returns null.
    /// </summary>
    private LandingGitResult? PushCredentialRefusal()
    {
        var reason = ServerPushCredential.Refusal(_pushCredentialTokenFile, _pushCredentialPolicyPath);
        return reason is null ? null : new LandingGitResult(1, "", reason);
    }

    /// <summary>
    /// CARD-1776. A configured identity file that is missing or has no user.name and user.email
    /// refuses before git starts; CARD-1787: so does one with any other key or section
    /// (git_identity_invalid). An empty path returns null (the desktop).
    /// </summary>
    private LandingGitResult? IdentityRefusal()
    {
        var reason = ServerGitIdentity.Refusal(_identityFile);
        return reason is null ? null : new LandingGitResult(1, "", reason);
    }

    /// <summary>
    /// The configured identity replaces the inherited global gitconfig, including one a subclass
    /// cleared while making the rest of the environment identity-free. Called after
    /// <see cref="ConfigureProcess"/> so the probe and the child agree. CARD-1787: it first removes
    /// every variable that outranks the global file (<see cref="ServerGitIdentity.ScrubInherited"/>),
    /// so the fixed maintenance entries appended after it are the only GIT_CONFIG_COUNT entries.
    /// An empty setting (the desktop) leaves the environment as it was.
    /// </summary>
    private void ApplyIdentity(ProcessStartInfo start)
    {
        if (_identityFile is null)
            return;
        ServerGitIdentity.ScrubInherited(start.Environment);
        start.Environment["GIT_CONFIG_GLOBAL"] = _identityFile;
    }

    protected virtual void ConfigureProcess(ProcessStartInfo start) { }

    /// <summary>The started child's start identity, or false once it has exited and the platform
    /// can no longer report it (CARD-0661). A test seam: Windows always reads it through the handle.</summary>
    protected virtual bool TryReadStartIdentity(Process child, out long startTicks)
        => RepositoryChildJournal.TryStartTicks(child, out startTicks);

    // Keep the overridable launch seam looking at the original git arguments.
    // Bind by start object, so even a nested launch cannot pick up this journal.
    private readonly ConcurrentDictionary<ProcessStartInfo, RepositoryChildJournal> _launches = new();

    protected virtual Process? StartProcess(ProcessStartInfo start) =>
        _launches.TryGetValue(start, out var journal) ? journal.Start(start) : Process.Start(start);

    private Process StartProcess(ProcessStartInfo start, RepositoryChildJournal? journal)
    {
        if (journal is not null) _launches[start] = journal;
        try { return StartProcess(start) ?? throw new IOException("git_start_failed"); }
        catch (Exception ex) when (journal is not null)
        {
            // Redirected stream setup can fail after creation. Leave the intent in place
            // and close only our copy. Linux children inherit it, Windows requires explicit recovery.
            if (CreatedNoChild(ex)) journal.NotStarted();
            else journal.Dispose();
            throw;
        }
        finally { if (journal is not null) _launches.TryRemove(start, out _); }
    }

    /// <summary>CARD-1436: the git processes the index-lock census inspects. The host list by default;
    /// a test fixture narrows it to its own children.</summary>
    protected virtual GitIndexLock.IProcessSource GitProcesses => GitIndexLock.HostProcessSource.Instance;

    public virtual async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        => await ExecuteAsync(repository, arguments, null, new LandingGitRunOptions(), ct);

    public virtual async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments,
        LandingGitRunOptions options, CancellationToken ct)
        => await ExecuteAsync(repository, arguments, null, options, ct);

    public virtual async Task<LandingGitResult> RunOwnedAsync(string repository, IReadOnlyList<string> arguments,
        Func<int, long, CancellationToken, Task> started, CancellationToken ct)
        => await ExecuteAsync(repository, arguments, started, new LandingGitRunOptions(), ct);

    public virtual Task<bool?> IsJournalChildAliveAsync(int processId, long startTicks, string? kernelIdentity, CancellationToken ct)
    {
        if (!OperatingSystem.IsLinux()) return IsProcessAliveAsync(processId, startTicks, ct);
        ct.ThrowIfCancellationRequested();
        if (startTicks <= 0) return Task.FromResult<bool?>(null);
        return Task.FromResult<bool?>(LinuxProcessIdentity.ObserveJournal(processId, kernelIdentity) switch
        {
            LinuxChildState.Alive => true,
            LinuxChildState.Dead or LinuxChildState.Reused => false,
            _ => null
        });
    }

    public async Task<bool?> HasRevertedPatchAsync(string repository, string source, string target,
        IReadOnlyList<string> skipped, string ignoredPath, CancellationToken ct)
    {
        // Keep mixed commits. Only the walk excludes the generated path, never the patch comparison.
        var branch = await RunAsync(repository, ["rev-list", "--full-history", "--no-merges", "--topo-order",
            target + ".." + source, "--", ":(exclude,top,literal)" + ignoredPath], ct);
        if (!branch.Succeeded) return null;
        var sourceHistory = branch.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var skips = skipped.ToHashSet();
        var oldestSkip = Array.FindLastIndex(sourceHistory, skips.Contains);
        if (oldestSkip < 0) return false;
        var sourceCommits = sourceHistory[..(oldestSkip + 1)];
        var candidates = sourceCommits.Where(skips.Contains).ToArray();

        var inverse = await PatchIdsAsync(candidates, reverse: true);
        var forward = await PatchIdsAsync(sourceCommits, reverse: false);
        if (inverse is null || forward is null) return null;
        var sourceLatest = Latest(sourceCommits, forward);

        // Exclude the source's own undos before either target check. A clean no-op proves
        // a full undo even when one target commit undid several patches.
        var tree = await RunAsync(repository, ["rev-parse", "--verify", target + "^{tree}"], ct);
        var targetTree = tree.Output.Trim();
        if (!tree.Succeeded || !GitObjectId.IsFull(targetTree)) return null;
        var conflicts = new List<(string Patch, string Undo)>();
        foreach (var commit in candidates)
        {
            if (!forward.TryGetValue(commit, out var patch) || !inverse.TryGetValue(commit, out var undo))
                return null;
            if (IsUndone(sourceLatest, patch, undo)) continue;
            var reverse = await RunAsync(repository,
                ["merge-tree", "--write-tree", "--merge-base=" + commit, target, commit + "^"], ct);
            if (reverse.ExitCode == 1)
                conflicts.Add((patch, undo));
            else if (!reverse.Succeeded)
                return null;
            // A clean no-op is our own older commit, not a revert by someone else.
            // A conflict still has to be checked: the source may have put the change back.
            else if (reverse.Output.Trim() == targetTree && !sourceLatest.ContainsKey(undo))
                return true;
        }
        if (conflicts.Count == 0) return false;

        // After a conflicting edit, exact inverses miss partial, mixed, overlapping multi-patch,
        // changed-context, merge-commit and whitespace-only undos.
        // '=' marks target copies of source patches. Stop at the oldest such landing.
        var walk = await RunAsync(repository,
            ["rev-list", "--left-only", "--cherry-mark", "--no-merges", "--topo-order", target + "..." + source], ct);
        if (!walk.Succeeded) return null;
        var history = walk.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var oldest = Array.FindLastIndex(history, line => line[0] == '=');
        if (oldest < 0) return null;

        var commits = history.Take(oldest + 1).Select(line => line[1..]).ToArray();
        var landed = await PatchIdsAsync(commits, reverse: false);
        if (landed is null) return null;
        var targetLatest = Latest(commits, landed);
        return conflicts.Any(pair => IsUndone(targetLatest, pair.Patch, pair.Undo));

        // Newest first. An intervening reapplication supersedes an earlier inverse.
        static Dictionary<string, int> Latest(string[] history, Dictionary<string, string> ids)
        {
            var latest = new Dictionary<string, int>();
            for (var i = 0; i < history.Length; i++)
                if (ids.TryGetValue(history[i], out var patch))
                    latest.TryAdd(patch, i);
            return latest;
        }

        static bool IsUndone(Dictionary<string, int> latest, string patch, string undo) =>
            latest.TryGetValue(undo, out var reverted) && latest.TryGetValue(patch, out var applied)
            && reverted < applied;

        async Task<Dictionary<string, string>?> PatchIdsAsync(IEnumerable<string> ids, bool reverse)
        {
            // -R swaps a/ and b/ too. Suppress both prefixes for a comparable patch id.
            // Batch object diffs without another walk or buffering the full history's patches.
            string[] args = ["diff-tree", "--stdin", "--root", "-p", "--no-prefix", "--no-renames",
                "--no-color", "--no-ext-diff", "--no-textconv", "--full-index"];
            var result = new Dictionary<string, string>();
            foreach (var batch in ids.Chunk(128))
            {
                var input = Encoding.ASCII.GetBytes(string.Join('\n', batch) + "\n");
                var diff = await RunGitInputBytesAsync(repository, reverse ? [.. args, "-R"] : args, input, ct);
                if (diff.ExitCode != 0) return null;
                var patches = await RunGitInputBytesAsync(repository, ["patch-id", "--stable"], diff.Output, ct);
                if (patches.ExitCode != 0) return null;
                foreach (var line in Encoding.ASCII.GetString(patches.Output).Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (line.Trim().Split(' ') is not [var patch, var commit]
                        || !GitObjectId.IsFull(patch) || !GitObjectId.IsFull(commit)) return null;
                    result[commit] = patch;
                }
            }
            return result;
        }
    }

    public Task<bool?> IsProcessAliveAsync(int processId, long startTicks, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited) return Task.FromResult<bool?>(false);
            return Task.FromResult<bool?>(RepositoryChildJournal.TryStartTicks(process, out var ticks) && ticks == startTicks);
        }
        catch (ArgumentException) { return Task.FromResult<bool?>(false); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { return Task.FromResult<bool?>(null); }
    }

    /// <summary>
    /// <c>git check-ref-format &lt;ref&gt;</c> reads no repository: its verdict depends on the ref string
    /// and on git being able to start and read its configuration (a broken global config is exit 128).
    /// Valid (0) and invalid (1) verdicts for branch refs (<c>refs/heads/…</c>) are memoised per
    /// instance, so one land no longer re-validates the same destination 13 times; 128 and every other
    /// failure are asked again. Per-land refs (pins, observation refs) carry a GUID and are never
    /// repeated, so they are not kept: the memo stays a small set of branch names. Per instance
    /// because a subclass may give its children another environment (<see cref="ConfigureProcess"/>).
    /// The virtual <see cref="RunAsync(string, IReadOnlyList{string}, CancellationToken)"/> still
    /// sees every call, so test seams that trace or fault the command are unaffected.
    /// </summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LandingGitResult> RefFormatVerdicts =
        new(StringComparer.Ordinal);

    private const int RefFormatVerdictLimit = 4096;

    private static bool IsRefFormatCheck(IReadOnlyList<string> arguments) =>
        arguments.Count == 2 && arguments[0] == "check-ref-format"
        && arguments[1].StartsWith("refs/heads/", StringComparison.Ordinal);

    private async Task<LandingGitResult> ExecuteAsync(string repository, IReadOnlyList<string> arguments,
        Func<int, long, CancellationToken, Task>? started, LandingGitRunOptions options, CancellationToken ct)
    {
        if (IdentityRefusal() is { } identity)
            return identity;
        if (ServerPushCredential.IsRemoteCommand(arguments) && PushCredentialRefusal() is { } missing)
            return missing;
        if (started is null && GitPushUrlCache.IsCommand(arguments) && InProcessGitReads.Enabled && InProcessEligible())
            return await PushUrlAsync(repository, arguments, options, ct);
        // Create-only land pins and the land worktree lock: written in process when libgit2's write is git's (no
        // child, so no journal). A cancelled call is left to the git path (checked before the write: a completed
        // write is never reported as cancelled).
        if (started is null && !ct.IsCancellationRequested && InProcessGitWrites.Handles(arguments)
            && InProcessGitReads.Enabled && InProcessEligible()
            && InProcessGitWrites.TryWrite(repository, arguments, _childEnvironment) is { } pinned)
        {
            Scope?.Profile.InProcessHit(arguments);
            ServerGitProcess.Span("landing", arguments)?.SetTag("git.spawned", false).Dispose();
            return pinned;
        }
        if (started is null && !IsMutating(arguments) && InProcessAnswer(repository, arguments) is { } inProcess)
        {
            ct.ThrowIfCancellationRequested();
            Scope?.Profile.InProcessHit(arguments);
            ServerGitProcess.Span("landing", arguments)?.SetTag("git.spawned", false).Dispose();
            return inProcess;
        }
        if (started is null && IsRefFormatCheck(arguments))
        {
            if (RefFormatVerdicts.TryGetValue(arguments[1], out var verdict))
            {
                ct.ThrowIfCancellationRequested();
                Scope?.Profile.RefFormatHit();
                return verdict;
            }
            var checkedFormat = await ExecuteScopedAsync(repository, arguments, started, options, ct);
            if (checkedFormat.ExitCode is 0 or 1 && RefFormatVerdicts.Count < RefFormatVerdictLimit)
                RefFormatVerdicts.TryAdd(arguments[1], checkedFormat);
            return checkedFormat;
        }
        return await ExecuteScopedAsync(repository, arguments, started, options, ct);
    }

    private readonly GitPushUrlCache _pushUrls = new();

    /// <summary>
    /// <c>remote get-url --push --all origin</c>: git's last answer while the config files that decide
    /// it are unchanged (<see cref="GitPushUrlCache"/>). A miss lists git's config origins (one extra,
    /// unprofiled read), hashes those files, asks git, and keeps the answer only if the files did not
    /// change meanwhile.
    /// </summary>
    private async Task<LandingGitResult> PushUrlAsync(string repository, IReadOnlyList<string> arguments,
        LandingGitRunOptions options, CancellationToken ct)
    {
        if (_pushUrls.TryGet(repository) is { } cached)
        {
            ct.ThrowIfCancellationRequested();
            Scope?.Profile.InProcessHit();
            return cached;
        }
        // One local url and no pushurl: libgit2 reads it with no child at all (InProcessGitReads.TryAnswerRemoteUrl).
        if (InProcessAnswer(repository, arguments) is { } inProcess)
        {
            ct.ThrowIfCancellationRequested();
            Scope?.Profile.InProcessHit(arguments);
            ServerGitProcess.Span("landing", arguments)?.SetTag("git.spawned", false).Dispose();
            return inProcess;
        }
        (string Path, string Hash)[]? before = null;
        try
        {
            var listing = await ExecuteProcessAsync(repository, GitPushUrlCache.Listing, null, new LandingGitRunOptions(), ct);
            if (listing.Succeeded && _childEnvironment is { } env
                && GitPushUrlCache.Files(repository, listing.Output, env) is { } files)
                before = GitPushUrlCache.Stamp(files);
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { before = null; }
        var answer = await ExecuteScopedAsync(repository, arguments, null, options, ct);
        if (before is not null) _pushUrls.Store(repository, answer, before);
        return answer;
    }

    private IReadOnlyDictionary<string, string?>? _childEnvironment;
    private bool? _inProcessEligible;

    /// <summary>
    /// Whether this instance's git children read the same repository libgit2 opens. A probe start
    /// info is passed through <see cref="ConfigureProcess"/> once: another executable, or any variable
    /// that redirects the repository, turns in-process reads off. Config differences (HOME,
    /// GIT_CONFIG_*) do not matter to the ref and object reads, which read no config; a status or
    /// ls-files --others answer is given only where the child's status config agrees with libgit2's
    /// (<see cref="GitStatusConfigAgreement"/>, against the child environment kept here), and a
    /// <c>remote get-url &lt;name&gt;</c> only where nothing in that child's config but the repository's one local URL
    /// could decide it (<see cref="InProcessGitReads.TryAnswerRemoteUrl"/>). A config that would make git
    /// itself fail (broken file, safe.directory refusal) is then seen by the next git command instead,
    /// and every mutation is still a git process.
    /// </summary>
    private bool InProcessEligible()
    {
        if (_inProcessEligible is { } known) return known;
        var probe = new ProcessStartInfo("git");
        bool eligible;
        try
        {
            ConfigureProcess(probe);
            ApplyIdentity(probe);
            _childEnvironment = new Dictionary<string, string?>(probe.Environment,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            eligible = InProcessGitReads.ChildReadsSameRepository(probe);
        }
        catch (Exception) { eligible = false; }
        _inProcessEligible = eligible;
        return eligible;
    }

    private LandingGitResult? InProcessAnswer(string repository, IReadOnlyList<string> arguments)
    {
        if (GitTreeVerdict.RequiresStandardError(arguments)) return null;
        if (!InProcessGitReads.Enabled || !InProcessEligible() || arguments.Count == 0) return null;
        if (arguments[0] is "status" or "ls-files" or "-c")
            return AnswerWorkingTreeReadsInProcess
                ? InProcessGitStatus.TryAnswer(repository, arguments, _childEnvironment) : null;
        // remote get-url [--push] [--all] <name> reads config: judged against the child environment kept here, never this process's.
        if (InProcessGitReads.IsRemoteGetUrl(arguments))
            return AnswerRemoteUrlsInProcess && _childEnvironment is { } child
                ? InProcessGitReads.TryAnswerRemoteUrl(repository, arguments, child) : null;
        return arguments[0] != "ls-remote" || AnswerRemoteReadsInProcess
            ? InProcessGitReads.TryAnswer(repository, arguments) : null;
    }

    /// <summary>
    /// Whether a status (clean or dirty, in git's porcelain layout), ls-files --others, an empty ls-files --unmerged
    /// and ls-files -v may be answered by libgit2 (<see cref="InProcessGitStatus"/>; a caller that needs git's
    /// standard error marks its status with <see cref="GitTreeVerdict"/>). A test that must exercise
    /// git's own working-tree reads turns it off.
    /// </summary>
    protected virtual bool AnswerWorkingTreeReadsInProcess => true;

    /// <summary>Whether <c>ls-remote</c> of a local-path remote may be answered in process (URL remotes never are).
    /// A test that must exercise git's own ls-remote turns it off.</summary>
    protected virtual bool AnswerRemoteReadsInProcess => true;

    /// <summary>Whether <c>remote get-url [--push] [--all] &lt;name&gt;</c> may be answered in process. A test that must
    /// exercise git's own answer and the push-URL cache in front of it (<see cref="GitPushUrlCache"/>) turns it off.</summary>
    protected virtual bool AnswerRemoteUrlsInProcess => true;

    private async Task<LandingGitResult> ExecuteScopedAsync(string repository, IReadOnlyList<string> arguments,
        Func<int, long, CancellationToken, Task>? started, LandingGitRunOptions options, CancellationToken ct)
    {
        var scope = Scope;
        if (scope is null) return await ExecuteProcessAsync(repository, arguments, started, options, ct);
        // Before the process starts, so a failed or cancelled mutation still forces a re-list.
        if (ChangesRegistrations(arguments, out var topology)) scope.Invalidate(topology);
        var clock = Stopwatch.StartNew();
        try { return await ExecuteProcessAsync(repository, arguments, started, options, ct); }
        finally { scope.Profile.Record(arguments, clock.Elapsed); }
    }

    private async Task<LandingGitResult> ExecuteProcessAsync(string repository, IReadOnlyList<string> arguments,
        Func<int, long, CancellationToken, Task>? started, LandingGitRunOptions options, CancellationToken ct)
    {
        using var span = ServerGitProcess.Span("landing", arguments);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(options.Budget ?? DefaultBudget);
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = repository, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        ConfigureProcess(start);
        ApplyIdentity(start);
        ServerGitProcess.DisableAutoMaintenance(start);
        // Use Git's own patch-ID decisions. The merge backend reports skips even when
        // advice.skippedCherryPicks is off. Only full object IDs may leave this boundary.
        var trackSkips = arguments is [.., "rebase", var target] && GitObjectId.IsFull(target);
        if (trackSkips)
        {
            start.Environment["LC_ALL"] = "C";
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("rebase.backend=merge");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("core.abbrev=no");
        }
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var mutating = IsMutating(arguments);
        using var owned = mutating || OperatingSystem.IsLinux() ? CreateOwnedMarker(WriteChildLog) : null;
        if (!mutating) owned?.Apply(start);
        var journal = mutating ? await RepositoryChildJournal.BeginGitAsync(repository, options.Child, start, owned, ct) : null;
        // CARD-0824 S4a round 3 Review B-1: writing the journal awaits. A caller's switch is read here, last before the
        // child starts; a refusal starts nothing and clears the unstarted journal.
        if (journal is not null)
        {
            string? refused;
            try { refused = await DestructiveRefusalAsync(ct); }
            catch { journal.NotStarted(); throw; }
            if (refused is not null) { journal.NotStarted(); return new(1, "", refused); }
        }
        // After configuration: a ConfigureProcess that clears GIT_OPTIONAL_LOCKS must not win (CARD-1453).
        ServerGitProcess.SuppressOptionalLocks(start);
        // CARD-2772: GIT_EDITOR outranks -c core.editor. Git for Windows runs that value through sh
        // and strips backslashes, so an inherited "cmd.exe /c exit 0" never commits and an index-only
        // conflict is refused before regeneration. ":" is git's no-op editor.
        if (NeedsNoOpEditor(arguments))
        {
            start.Environment["GIT_EDITOR"] = ":";
            start.Environment["GIT_SEQUENCE_EDITOR"] = ":";
        }
        var process = StartProcess(start, journal);
        owned?.Attach(process, WriteChildLog);
        var disposeProcess = true;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            try
            {
                if (journal is not null || started is not null)
                {
                    // One identity read serves the journal and the caller, so they cannot disagree.
                    // CARD-0661: a child that already exited may have no start identity left to read;
                    // the journal records its root as completed and the caller's unknown-identity
                    // state is the conservative one. We await its exit below either way.
                    var identified = TryReadStartIdentity(process, out var startTicks);
                    if (!identified && !process.HasExited) throw new InvalidOperationException("owned_child_identity_unavailable");
                    if (journal is not null) await journal.StartedAsync(process.Id, identified ? startTicks : null, ct);
                    if (started is not null && identified) await started(process.Id, startTicks, ct);
                }
                await process.WaitForExitAsync(budget.Token);
                // A normal exit waits for EOF with no second deadline. The budget bounds the kill
                // path only: a grandchild that keeps a pipe open after success must not become
                // git_timeout, and the journal stays until those pipes close.
                await Task.WhenAll(output, error).WaitAsync(owned?.UsesLinuxCensus == true ? ct : CancellationToken.None);
            }
            catch
            {
                // The Process handle, not a subsequently looked-up PID, identifies this child.
                // KillDrainGrace bounds the drain: a grandchild the tree kill cannot see must not
                // extend this past the budget by its own lifetime (CARD-1076, Windows 30.5s on a 2s budget).
                // The journal is removed only once the abandoned streams close, so a crash while the
                // holder lives still leaves a record for the recover-repository-children command.
                var handedOff = false;
                var drained = false;
                try
                {
                    handedOff = await ReleaseChildAsync(process, owned, journal, null, [output, error]);
                    drained = !handedOff;
                }
                catch
                {
                    // The drain faulted before an abandon continuation existed. Leave the journal.
                    journal?.Dispose();
                }
                if (handedOff) disposeProcess = false;
                else if (drained && process.HasExited) journal?.Exited(process);
                _cardFiles?.NoteServerGit(repository, arguments);
                if (!ct.IsCancellationRequested && budget.IsCancellationRequested) throw new TimeoutException("git_timeout");
                throw;
            }
            // Never expose Git stderr (endpoints/hooks may contain secrets). The journal stays until
            // the drain above finishes, so a worker death while the pipes are open still fences.
            journal?.Exited(process);
            _cardFiles?.NoteServerGit(repository, arguments);
            string? rebaseHead = null;
            if (process.ExitCode == 0 && arguments.Contains("rebase") && !arguments.Contains("--abort"))
            {
                var head = await ExecuteAsync(repository, ["rev-parse", "--verify", "HEAD^{commit}"], null, new LandingGitRunOptions(), ct);
                if (head.Succeeded) rebaseHead = head.Output.Trim();
            }
            const string skipped = "warning: skipped previously applied commit ";
            var stderr = await error;
            return new(process.ExitCode, await output,
                process.ExitCode == 0 ? "" : $"git_exit_{process.ExitCode}")
            {
                RebaseHeadSha = rebaseHead,
                WroteStandardError = stderr.Length != 0,
                SkippedCherryPicks = trackSkips && stderr.Contains(skipped, StringComparison.Ordinal)
                    ? stderr.Split(['\r', '\n']).Where(line => line.StartsWith(skipped, StringComparison.Ordinal))
                        .Select(line => line[skipped.Length..]).Where(GitObjectId.IsFull).ToArray()
                    : [],
            };
        }
        finally
        {
            if (disposeProcess) process.Dispose();
        }
    }

    /// <summary>Kill the root and wait at most <see cref="KillDrainGrace"/> for it and its redirected
    /// streams. Returns true when those streams were abandoned. The caller must then not dispose
    /// <paramref name="process"/> or <paramref name="keepUntilClosed"/>. After both streams close, the
    /// continuation releases <paramref name="journal"/> and only then disposes the handle. The
    /// journal deleter does not touch the Process. Disposing earlier closes the read ends and looks
    /// like EOF while a grandchild still holds the pipes. A crash before the streams close leaves the file.
    /// When the killed set has exited and the pipe is still open, the drain is tried once more for
    /// <see cref="KillDrainGrace"/>. A holder that carries <paramref name="owned"/> keeps the record.
    /// When <paramref name="owned"/> proves no such holder is alive, the pipe is held by a stranger
    /// and the record is removed now (<c>pipe_open_unowned</c>); the handle still waits for EOF.</summary>
    internal async Task<bool> ReleaseChildAsync(Process process, OwnedChildMarker? owned, RepositoryChildJournal? journal,
        IDisposable? keepUntilClosed, Task[] streams, Action<string>? log = null)
    {
        var write = log ?? WriteChildLog;
        var linux = owned?.UsesLinuxCensus == true;
        var report = OwnedProcessTree.TreeKillReport.None;
        if (linux)
        {
            var members = await owned!.TerminateLinuxMembersAsync(process, write);
            if (members.State != OwnedGitMembershipState.Empty)
            {
                // An unreadable neighbour can keep the census inconclusive after
                // EOF. Require the same inherited-lock proof on either side of EOF.
                var canCheckLock = members.Survivors == 0 && RootExited(process);
                journal?.Dispose();
                var closed = StreamsDrained(streams);
                if (canCheckLock && closed && journal?.IsUnlocked == true)
                {
                    write(DecisionLine("repository_child_journal_release", process, report, closed, "removed"));
                    return false; // Caller owns the normal exit and journal removal.
                }
                var pendingPipe = canCheckLock && !closed;
                write(DecisionLine("repository_child_journal_handoff", process, report,
                    closed, pendingPipe ? "pipe_open" : "join_unconfirmed"));
                ObserveAbandoned(streams, () =>
                {
                    try
                    {
                        if (pendingPipe && StreamsDrained(streams) && journal?.IsUnlocked == true)
                            journal.StreamsClosed();
                    }
                    finally
                    {
                        DisposeAbandoned(process, keepUntilClosed);
                    }
                });
                return true;
            }
        }
        else
        {
            report = TryKillTree(process);
            owned?.TerminateMembers(SafePid(process), write);
        }
        var drained = false;
        using (var grace = new CancellationTokenSource(KillDrainGrace))
        {
            try
            {
                if (!process.HasExited)
                    await process.WaitForExitAsync(grace.Token);
                if (streams.Length > 0)
                    await Task.WhenAll(streams).WaitAsync(grace.Token);
                drained = true;
            }
            catch (OperationCanceledException)
            {
                // The tree walk can miss the root when an intermediate job already reaped it.
                if (!linux) TryKillRoot(process);
                try
                {
                    if (!process.HasExited)
                    {
                        using var root = new CancellationTokenSource(KillDrainGrace);
                        await process.WaitForExitAsync(root.Token);
                    }
                }
                catch (OperationCanceledException) { }

                if (RootExited(process) && (linux || HoldersGone(report)))
                {
                    if (streams.Length == 0 || StreamsDrained(streams))
                        drained = true;
                    else
                    {
                        // The sealed set and its late children have exited. One more grace lets
                        // the pipe reach EOF. A holder outside that set is still running, so this
                        // wait stays inside the grace instead of that holder's lifetime.
                        try
                        {
                            using var again = new CancellationTokenSource(KillDrainGrace);
                            await Task.WhenAll(streams).WaitAsync(again.Token);
                            drained = true;
                        }
                        catch (OperationCanceledException) { }
                    }
                }
            }
        }

        var pipeDrained = streams.Length == 0 || StreamsDrained(streams);
        if (drained && RootExited(process))
        {
            write(DecisionLine("repository_child_journal_release", process, report, pipeDrained, "removed"));
            return false;
        }

        // The exit is read when the streams actually close, not at this grace snapshot.
        // A root that is still dying here used to leave delete unset, and the continuation
        // then disposed the handle without removing the journal. The recorded root can exit
        // a moment later while a pipe holder is still alive; the fence drops only once both
        // are true. Waiting here would stretch the caller out to that holder's lifetime.
        Action? closeJournal = journal is null ? null : journal.StreamsClosed;
        var retained = keepUntilClosed;
        // The root, the sealed set and its late children are confirmed dead and only the pipe is
        // open. The fence stays for a holder proven ours; with no live owned process it would only
        // wait for a stranger's lifetime, and a stale fence blocks every land on the repository.
        bool? ownedAlive = null;
        if (closeJournal is not null && owned is not null && RootExited(process) && (linux || HoldersGone(report)))
            ownedAlive = linux ? false : OwnedHolderAlive(owned);
        if (ownedAlive == false)
        {
            var removed = false;
            try
            {
                closeJournal!();
                removed = true;
            }
            catch (IOException)
            {
                // Removal annotated the record and kept it. The EOF continuation below retries.
                Console.Error.WriteLine("repository_child_journal_cleanup_continuation_failed");
            }
            if (removed)
            {
                write(DecisionLine("repository_child_journal_release", process, report, pipeDrained, "pipe_open_unowned"));
                ObserveAbandoned(streams, () => DisposeAbandoned(process, retained));
                return true;
            }
        }

        var reason = !RootExited(process) ? "root_alive" : !HoldersGone(report) ? "live_holder"
            : ownedAlive == true ? "owned_holder" : "pipe_open";
        write(DecisionLine("repository_child_journal_handoff", process, report, pipeDrained, reason));
        ObserveAbandoned(streams, () =>
        {
            var waitForRoot = false;
            try
            {
                if (closeJournal is null || !StreamsDrained(streams))
                {
                    journal?.Dispose();
                    return;
                }
                if (RootExited(process))
                {
                    closeJournal();
                    return;
                }
                waitForRoot = true;
                var pid = SafePid(process);
                Console.Error.WriteLine($"repository_child_journal_waiting_for_root pid={pid}");
                _ = Task.Run(() =>
                {
                    try
                    {
                        try { process.WaitForExit(AbandonedRootExitBound); }
                        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                        { }
                        if (RootExited(process)) closeJournal();
                        else Console.Error.WriteLine($"repository_child_journal_retained_running_root pid={pid} reason=exit_wait_bound");
                    }
                    catch (IOException)
                    {
                        Console.Error.WriteLine("repository_child_journal_cleanup_continuation_failed");
                    }
                    finally { DisposeAbandoned(process, retained); }
                });
            }
            catch (IOException)
            {
                Console.Error.WriteLine("repository_child_journal_cleanup_continuation_failed");
            }
            finally
            {
                if (!waitForRoot) DisposeAbandoned(process, retained);
            }
        });
        return true;
    }

    /// <summary>Test seam for the ownership marker of one mutating child.</summary>
    internal virtual OwnedChildMarker CreateOwnedMarker(Action<string> log) => OwnedChildMarker.Create(log);

    /// <summary>Test seam for the ownership probe of the release decision.</summary>
    internal virtual bool? OwnedHolderAlive(OwnedChildMarker owned) => owned.AnyAlive();

    private static bool HoldersGone(OwnedProcessTree.TreeKillReport report) =>
        report.ReapWaited && report.StillAlive == 0 && report.FollowStillAlive == 0;

    private static bool StreamsDrained(Task[] streams)
    {
        foreach (var stream in streams)
            if (!stream.IsCompletedSuccessfully) return false;
        return true;
    }

    private static string DecisionLine(string kind, Process process, OwnedProcessTree.TreeKillReport report, bool pipeDrained, string reason)
    {
        var killedAlive = report.ReapWaited ? report.StillAlive : 0;
        var killedDead = report.ReapWaited ? Math.Max(0, report.Signalled - report.StillAlive) : 0;
        var reap = report.ReapWaited ? "waited" : "skipped";
        return $"{kind} root={SafePid(process)} exited={RootExited(process)} killed_alive={killedAlive} killed_dead={killedDead} follow_alive={report.FollowStillAlive} follow_killed={report.FollowKilled} wait_ms={report.WaitMilliseconds} pipe_drained={pipeDrained} reap={reap} reason={reason}";
    }

    private static void DisposeAbandoned(Process process, IDisposable? keepUntilClosed)
    {
        TryDispose(process);
        try { keepUntilClosed?.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    private static bool RootExited(Process process)
    {
        try { return process.HasExited; }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        { return false; }
    }

    private static int SafePid(Process process)
    {
        try { return process.Id; }
        catch (InvalidOperationException) { return 0; }
    }

    private static void TryDispose(Process process)
    {
        try { process.Dispose(); }
        catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        { }
    }

    /// <summary>Test seam. Production kills through <see cref="OwnedProcessTree"/>.
    /// Internal so the report type stays internal; friend assemblies can still override it.</summary>
    internal virtual OwnedProcessTree.TreeKillReport KillOwnedTree(Process process) =>
        OwnedProcessTree.Kill(process, log: WriteChildLog);

    /// <summary>Test seam. Production signals the owned root handle and does not walk a pid.</summary>
    protected virtual void KillOwnedRoot(Process process)
    {
        if (!process.HasExited)
            process.Kill(entireProcessTree: false);
    }

    /// <summary>Stderr line for one owned-child kill or journal decision. Tests collect it.</summary>
    protected virtual void WriteChildLog(string line) => Console.Error.WriteLine(line);

    private OwnedProcessTree.TreeKillReport TryKillTree(Process process)
    {
        try
        {
            // A dead Windows root can still have children (parent ids are not rewritten).
            // Linux skips that walk once the owned root has exited, inside OwnedProcessTree.
            return KillOwnedTree(process);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            Console.Error.WriteLine(OwnedProcessTree.KillFailed(SafePid(process), ex.GetType().Name));
            return OwnedProcessTree.TreeKillReport.None;
        }
    }

    private void TryKillRoot(Process process)
    {
        try { KillOwnedRoot(process); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
            Console.Error.WriteLine(OwnedProcessTree.KillFailed(SafePid(process), ex.GetType().Name));
        }
    }

    /// <summary>A broken pipe on stdin is git exiting before it reads. Observe that fault so a
    /// drain that has already moved on does not leave it unobserved. It is not descendant evidence.</summary>
    private static void ObserveStdinWrite(Task write)
    {
        if (write.IsCompleted)
        {
            _ = write.Exception;
            return;
        }
        _ = write.ContinueWith(
            static finished => { _ = finished.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static void ObserveAbandoned(Task[] streams, Action whenClosed)
    {
        if (streams.Length == 0)
        {
            whenClosed();
            return;
        }
        // Every completion, including a clean EOF. OnlyOnFaulted would leave the journal in place
        // after the holder exits. The action deletes the journal file and then disposes the handle.
        _ = Task.WhenAll(streams).ContinueWith(
            static (finished, state) =>
            {
                _ = finished.Exception;
                try { ((Action)state!)(); }
                catch (IOException)
                {
                    // Journal removal already logged/annotated its failure and kept the fence.
                    // Observe it here rather than losing it in an unobserved continuation task.
                    Console.Error.WriteLine("repository_child_journal_cleanup_continuation_failed");
                }
            },
            whenClosed,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>A subcommand that may write the repository. Its child carries a standing
    /// <see cref="RepositoryChildJournal"/> record from before <c>Process.Start</c> until its
    /// redirected streams have closed after the root exited.</summary>
    internal static bool IsMutating(IReadOnlyList<string> arguments) => arguments.Any(a => a is "rebase" or "merge" or "push" or "fetch" or "update-ref"
        or "add" or "remove" or "commit" or "checkout" or "checkout-index" or "restore" or "reset");

    /// <summary><c>rebase --continue</c> and <c>--skip</c> open an editor. See the call in <c>ExecuteProcessAsync</c>.</summary>
    internal static bool NeedsNoOpEditor(IReadOnlyList<string> arguments)
    {
        for (var i = 0; i < arguments.Count; i++)
        {
            if (arguments[i] is "-c" or "-C") { i++; continue; }
            return arguments[i] == "rebase" && i + 1 < arguments.Count && arguments[i + 1] is "--continue" or "--skip";
        }
        return false;
    }

    /// <summary>
    /// True only for a start failure that definitely created no child: CreateProcess (Windows) or
    /// exec (Unix, whose failed child has already exited) refusing the executable or its directory.
    /// </summary>
    internal static bool CreatedNoChild(Exception ex) => ex is System.ComponentModel.Win32Exception win32
        && (OperatingSystem.IsWindows()
            ? win32.NativeErrorCode is 2 or 3 or 5 or 193 or 267 // FILE/PATH_NOT_FOUND, ACCESS_DENIED, BAD_EXE_FORMAT, DIRECTORY
            : win32.NativeErrorCode is 2 or 8 or 13 or 20); // ENOENT, ENOEXEC, EACCES, ENOTDIR

    public Task<string> CanonicalDirectoryAsync(string path, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scope = Scope;
        // Existence stays live: a removed or pruned directory must still fail, never resolve from cache.
        if (scope is not null && scope.Canonical.TryGetValue(path, out var cached) && Directory.Exists(path))
        {
            scope.Profile.CanonicalHit();
            return Task.FromResult(cached);
        }
        var canonical = Canonicalize(path);
        if (scope is not null) scope.Canonical[path] = canonical;
        return Task.FromResult(canonical);
    }

    internal static string Canonicalize(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full)!;
        var current = root;
        foreach (var part in full[root.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var info = new DirectoryInfo(current);
            if (!info.Exists) throw new IOException("path_missing_or_inaccessible");
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                current = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName
                    ?? throw new IOException("path_alias_unresolved");
        }
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(current));
    }

    public async Task<string> CommonDirectoryAsync(string repository, CancellationToken ct)
    {
        var scope = Scope;
        if (scope is not null && scope.Common.TryGetValue(repository, out var cached) && Directory.Exists(repository))
            return cached;
        var result = await RequiredAsync(repository, ["rev-parse", "--path-format=absolute", "--git-common-dir"], ct);
        var common = await CanonicalDirectoryAsync(result.Trim(), ct);
        if (scope is not null) scope.Common[repository] = common;
        return common;
    }

    public Task<IReadOnlyList<LandingRegistration>> RegistrationsAsync(string repository, CancellationToken ct)
        => ListRegistrationsAsync(repository, live: false, ct);

    public Task<IReadOnlyList<LandingRegistration>> LiveRegistrationsAsync(string repository, CancellationToken ct)
        => ListRegistrationsAsync(repository, live: true, ct);

    /// <summary>CARD-0642 D-4. Inside an operation scope the parsed listing is reused until this
    /// instance runs a registration/HEAD mutation or the <c>&lt;common&gt;/worktrees</c> stamp moves.
    /// The stamp does not see another process switching an existing worktree's HEAD, so a
    /// <paramref name="live"/> read always lists (and refreshes the cache).</summary>
    private async Task<IReadOnlyList<LandingRegistration>> ListRegistrationsAsync(string repository, bool live, CancellationToken ct)
    {
        string[] list = ["worktree", "list", "--porcelain", "-z"];
        var scope = Scope;
        if (scope is null) return ParseRegistrations(await RequiredAsync(repository, list, ct));
        var stamp = await RegistrationStampAsync(repository, ct);
        if (!live && stamp is not null && scope.Registrations.TryGetValue(repository, out var cached) && cached.Stamp == stamp)
        {
            scope.Profile.RegistrationHit();
            return cached.Rows;
        }
        // Stamp before list: a change racing the listing leaves a stale stamp, which re-lists next time.
        var generation = scope.Generation;
        var rows = ParseRegistrations(await RequiredAsync(repository, list, ct));
        if (stamp is not null && generation == scope.Generation) scope.Registrations[repository] = (stamp.Value, rows);
        return rows;
    }

    private async Task<RegistrationStamp?> RegistrationStampAsync(string repository, CancellationToken ct)
    {
        try
        {
            var worktrees = Path.Combine(await CommonDirectoryAsync(repository, ct), "worktrees");
            if (!Directory.Exists(worktrees)) return new(DateTime.MinValue, -1);
            return new(Directory.GetLastWriteTimeUtc(worktrees), Directory.EnumerateFileSystemEntries(worktrees).Count());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null; // Unknown stamp: never serve or store a cached listing.
        }
    }

    /// <summary>CARD-0642 D-4: commands that can add/remove registrations or move a worktree's HEAD or branch.
    /// Leading global options (<c>-c key=value</c>, <c>-C path</c>) are skipped to find the subcommand;
    /// a subcommand not known to be read-only invalidates. <paramref name="topology"/> also drops
    /// cached canonical/common-dir resolutions.</summary>
    internal static bool ChangesRegistrations(IReadOnlyList<string> arguments, out bool topology)
    {
        topology = false;
        var index = LandingGitProfile.SubcommandIndex(arguments);
        if (index >= arguments.Count) return false;
        var rest = arguments.Skip(index + 1).ToList();
        switch (arguments[index])
        {
            case "worktree":
                topology = rest.Count == 0 || rest[0] != "list";
                return topology;
            case "symbolic-ref":
                return rest.Any(a => a is "-d" or "--delete") || rest.Count(a => !a.StartsWith('-')) >= 2;
            case "update-ref":
                return rest.Any(a => a is "--stdin" or "HEAD" || a.StartsWith("refs/heads/", StringComparison.Ordinal));
            case var read when ReadOnlyCommands.Contains(read):
                return false;
            default:
                // rebase, merge, checkout, switch, reset, commit, branch, gc, prune and anything unknown.
                topology = arguments[index] is "gc" or "prune";
                return true;
        }
    }

    /// <summary>Subcommands that never add/remove a registration or move a HEAD/branch. fetch/push
    /// write only remote or recovery refs (pins), per CARD-0642 D-4.</summary>
    private static readonly HashSet<string> ReadOnlyCommands = new(StringComparer.Ordinal)
    {
        "rev-parse", "show-ref", "status", "ls-files", "merge-base", "ls-remote", "fetch", "push",
        "check-ref-format", "for-each-ref", "cat-file", "remote", "config", "diff", "diff-tree", "diff-index",
        "log", "show", "rev-list", "ls-tree", "commit-tree", "hash-object", "name-rev", "describe", "version",
    };

    public ILandingOperationScope BeginOperationScope()
    {
        if (Scope is { } live) return new BorrowedScope(live.Profile);
        var scope = new OperationScope(this);
        _scope.Value = scope;
        return scope;
    }

    private readonly AsyncLocal<OperationScope?> _scope = new();
    private OperationScope? Scope => _scope.Value is { Disposed: false } live ? live : null;

    private readonly record struct RegistrationStamp(DateTime WorktreesWriteUtc, int Entries);

    private sealed class OperationScope(LandingGit owner) : ILandingOperationScope
    {
        private int _generation;
        public LandingGitProfile Profile { get; } = new();
        public bool Disposed { get; private set; }
        public int Generation => Volatile.Read(ref _generation);
        public ConcurrentDictionary<string, (RegistrationStamp Stamp, IReadOnlyList<LandingRegistration> Rows)> Registrations { get; }
            = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> Canonical { get; } = new(StringComparer.Ordinal);
        public ConcurrentDictionary<string, string> Common { get; } = new(StringComparer.Ordinal);

        public void Invalidate(bool topology)
        {
            Interlocked.Increment(ref _generation);
            Registrations.Clear();
            if (!topology) return;
            Canonical.Clear();
            Common.Clear();
        }

        public void Dispose()
        {
            Disposed = true;
            if (ReferenceEquals(owner._scope.Value, this)) owner._scope.Value = null;
        }
    }

    private sealed class BorrowedScope(LandingGitProfile profile) : ILandingOperationScope
    {
        public LandingGitProfile Profile { get; } = profile;
        public void Dispose() { }
    }

    /// <summary>
    /// Plain file operations inside the common directory: <c>git worktree remove</c> would validate
    /// and delete whatever occupies the path by then. The entry is renamed out of
    /// <c>worktrees/</c> in one step, so Git sees the registration either whole or gone.
    /// </summary>
    public virtual async Task<LandingGitResult> UnregisterWorktreeAsync(string repository, string worktreePath,
        string gitDirectory, CancellationToken ct)
    {
        var common = await CommonDirectoryAsync(repository, ct);
        var admin = Path.TrimEndingDirectorySeparator(Path.GetFullPath(gitDirectory));
        if (!PathsEqual(Path.GetDirectoryName(admin) ?? admin, Path.Combine(common, "worktrees")))
            return new(1, "", "registration_entry_outside_common");
        string recorded;
        try { recorded = (await File.ReadAllTextAsync(Path.Combine(admin, "gitdir"), ct)).Trim(); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        { return new(1, "", "registration_entry_missing"); }
        if (recorded.Length == 0 || !PathsEqual(recorded, Path.Combine(worktreePath, ".git")))
            return new(1, "", "registration_entry_mismatch");
        // CARD-0824 S4a round 3 Review B-1: the reads above await. A caller's switch is read here; nothing awaits
        // between this read and the move.
        if (await DestructiveRefusalAsync(ct) is { } refused) return new(1, "", refused);
        if (File.Exists(Path.Combine(admin, "locked"))) return new(1, "", "registration_locked");
        if (Exists(worktreePath)) return new(1, "", "worktree_path_recreated");
        var retired = WorktreeSetAside.RetiredAdminPath(common, worktreePath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(retired)!);
            if (Exists(retired)) WorktreeNoFollowDelete.Delete(retired);
            Directory.Move(admin, retired);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var code = ex.HResult & 0xFFFF;
            return new(code == 0 ? 1 : code, "", "registration_entry_move_failed");
        }
        // The registration is gone. CARD-1717 B-3: the administrative entry stays beside the set-aside
        // record until the set-aside tree is gone (WorktreeSetAside.TryClear), so a held remainder can still
        // be registered again by moving both back.
        // File I/O never passes ChangesRegistrations, so a cached worktree list would still name
        // this path and the caller would put the tree back (CARD-0721).
        Scope?.Invalidate(false);
        return new(0, "", "");

        static bool Exists(string path)
        {
            try { _ = File.GetAttributes(path); return true; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }
    }

    /// <summary>
    /// libgit2 first (<see cref="GitRepository"/>) when this runner's git children read the same repository libgit2
    /// opens; git commands through this runner otherwise, and wherever libgit2 cannot answer.
    /// </summary>
    public virtual IGitRepository Open(string path) => InProcessGitReads.Enabled && InProcessEligible()
        ? new GitRepository(this, path, () => Scope?.Profile.InProcessHit())
        : new GitCommandRepository(this, path);

    public async Task<bool> HasActiveSequencerAsync(string repository, CancellationToken ct)
        => HasSequencerAt(await CanonicalDirectoryAsync((await RequiredAsync(repository,
            ["rev-parse", "--absolute-git-dir"], ct)).Trim(), ct));

    internal static bool HasSequencerAt(string admin)
    {
        foreach (var name in new[] { "rebase-merge", "rebase-apply", "MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "sequencer" })
        {
            try { _ = File.GetAttributes(Path.Combine(admin, name)); return true; }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return false;
    }

    public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, CancellationToken ct)
        => InspectAsync(coordinates, LandInspectionScope.Full, ct);

    public Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, LandInspectionScope scope, CancellationToken ct)
        => InspectAsync(coordinates, scope, null, ct);

    public Task<LandSourceInspection> InspectReviewedSourceAsync(LandSourceCoordinates coordinates, string reviewedSha,
        CancellationToken ct) => InspectAsync(coordinates, LandInspectionScope.IdentityAndStatus, reviewedSha, ct);

    private async Task<LandSourceInspection> InspectAsync(LandSourceCoordinates coordinates, LandInspectionScope scope,
        string? reviewedSha, CancellationToken ct)
    {
        Scope?.Profile.Inspection();
        try
        {
            await ValidateBranchAsync(coordinates.RepositoryPath, coordinates.SourceFullRef, ct);
            await ValidateBranchAsync(coordinates.RepositoryPath, coordinates.TargetFullRef, ct);
            if (coordinates.SourceFullRef == coordinates.TargetFullRef) return new(null, "source_equals_target");
            var before = await IdentityAsync(coordinates, reviewedSha, ct);
            if (before.Reason is not null) return before;
            var snapshot = before.Snapshot!;
            if (HasSequencerAt(snapshot.GitDirectory)) return new(null, "active_sequencer");
            if (scope == LandInspectionScope.IdentityOnly) return before;
            // CARD-1714 (Debug 52410842): git status exits 0 with nothing listed under a directory it cannot open
            // (past MAX_PATH, unreadable) and only warns, so the listing proves clean only with core.longpaths (Git
            // for Windows) and a silent stderr. Lands and the guarded removal's re-check both read this.
            var statusArgs = new[] { "status", "--porcelain=v1", "-z", "--untracked-files=all", "--ignore-submodules=none" };
            // The listing is only tested for emptiness (Status is kept only when it is empty): a verdict.
            var status = await this.StatusWithStandardErrorAsync(snapshot.RegisteredPath, ["-c", "core.longpaths=true", .. statusArgs], ct);
            if (!status.Succeeded)
                return new(null, "status_error", LandCommandDiagnostic.FromCommand(statusArgs, status.ExitCode));
            var ignoredArgs = new[] { "ls-files", "--others", "--ignored", "--exclude-standard", "-z" };
            var ignoredPaths = ImmutableArray<string>.Empty;
            if (scope == LandInspectionScope.Full)
            {
                var ignored = await RunAsync(snapshot.RegisteredPath, ignoredArgs, ct);
                if (!ignored.Succeeded)
                    return new(null, "ignored_status_error", LandCommandDiagnostic.FromCommand(ignoredArgs, ignored.ExitCode));
                ignoredPaths = ignored.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToImmutableArray();
            }
            var after = await IdentityAsync(coordinates, reviewedSha, ct);
            if (after.Reason is not null || after.Snapshot != snapshot) return new(null, "source_changed");
            if (status.Output.Length != 0) return new(null, "source_dirty");
            if (status.WroteStandardError)
                return new(null, "status_untrusted", LandCommandDiagnostic.FromCommand(statusArgs, status.ExitCode));
            return new(snapshot with { Status = status.Output, IgnoredPaths = ignoredPaths }, null);
        }
        catch (LandingGitCommandException ex)
        {
            return new(null, "identity_io_error", LandCommandDiagnostic.FromCommandException(ex));
        }
        catch (UnauthorizedAccessException ex)
        {
            return new(null, "identity_inaccessible", LandCommandDiagnostic.FromIo(ex));
        }
        catch (IOException ex)
        {
            return new(null, "identity_io_error", LandCommandDiagnostic.FromIo(ex));
        }
        catch (ArgumentException) { return new(null, "invalid_identity"); }
    }

    public async Task<LandRecoveryCheckoutInspection> InspectRecoveryCheckoutAsync(
        LandSourceCoordinates coordinates, string oldSha, string expectedSha, CancellationToken ct)
    {
        // A reset destroys the old checkout. Every unsupported or unreadable input is a refusal.
        try
        {
            var before = await InspectAsync(coordinates, LandInspectionScope.IdentityOnly, ct);
            if (!before.Accepted || before.Snapshot!.HeadSha != expectedSha)
                return LandRecoveryCheckoutInspection.Refused("adopt_local_changed");
            var path = before.Snapshot.RegisteredPath;
            // Refuse filter-bearing checkouts before any diff can ask Git to clean worktree bytes.
            var changedAttributes = await RunAsync(path,
                ["diff-tree", "--no-commit-id", "--name-only", "-r", "-z", oldSha, expectedSha], ct);
            if (!changedAttributes.Succeeded || changedAttributes.Output.Contains('\uFFFD')
                || changedAttributes.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                    .Any(x => x == ".gitattributes" || x.EndsWith("/.gitattributes", StringComparison.Ordinal)))
                return LandRecoveryCheckoutInspection.Refused();
            var trees = new Dictionary<string, string>(StringComparer.Ordinal);
            var paths = new HashSet<string>(StringComparer.Ordinal);
            var reviewedPaths = new HashSet<string>(OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var reviewedParents = new HashSet<string>(reviewedPaths.Comparer);
            foreach (var sha in new[] { oldSha, expectedSha }.Distinct(StringComparer.Ordinal))
            {
                var listed = await RunAsync(path, ["ls-tree", "-r", "-z", sha], ct);
                if (!listed.Succeeded || listed.Output.Contains('\uFFFD'))
                    return LandRecoveryCheckoutInspection.Refused();
                trees.Add(sha, listed.Output);
                foreach (var row in listed.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                {
                    var tab = row.IndexOf('\t');
                    if (tab < 0) return LandRecoveryCheckoutInspection.Refused();
                    var relative = row[(tab + 1)..];
                    if (relative.Length == 0 || relative.Contains('\uFFFD'))
                        return LandRecoveryCheckoutInspection.Refused();
                    paths.Add(relative);
                    if (sha == expectedSha)
                    {
                        reviewedPaths.Add(relative);
                        for (var slash = relative.LastIndexOf('/'); slash >= 0;
                             slash = relative.LastIndexOf('/', slash - 1))
                            reviewedParents.Add(relative[..slash]);
                    }
                }
            }
            var attrInput = Encoding.UTF8.GetBytes(string.Join('\0', paths) + '\0');
            var attrResult = paths.Count == 0 ? (ExitCode: 0, Output: Array.Empty<byte>())
                : await RunGitInputBytesAsync(path,
                    ["check-attr", "--all", "-z", "--stdin"], attrInput, ct);
            if (attrResult.ExitCode != 0) return LandRecoveryCheckoutInspection.Refused();
            var attrOutput = Encoding.UTF8.GetString(attrResult.Output);
            if (attrOutput.Contains('\uFFFD')) return LandRecoveryCheckoutInspection.Refused();
            var attrFields = attrOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (attrFields.Length % 3 != 0) return LandRecoveryCheckoutInspection.Refused();
            var attrsByPath = new Dictionary<string, (string? Text, string? Eol)>(StringComparer.Ordinal);
            for (var i = 0; i < attrFields.Length; i += 3)
            {
                var relative = attrFields[i];
                var name = attrFields[i + 1];
                var value = attrFields[i + 2];
                if (!paths.Contains(relative) || name is not ("text" or "eol")
                    || name == "eol" && value is not ("lf" or "crlf")
                    || name == "text" && value is not ("set" or "unset" or "auto"))
                    return LandRecoveryCheckoutInspection.Refused();
                attrsByPath.TryGetValue(relative, out var found);
                if (name == "eol" && found.Eol is not null || name == "text" && found.Text is not null)
                    return LandRecoveryCheckoutInspection.Refused();
                attrsByPath[relative] = name == "eol" ? (found.Text, value) : (value, found.Eol);
            }
            async Task<bool> CleanDiff(params string[] args) =>
                (await RunAsync(path, args, ct)).ExitCode == 0;
            if (!await CleanDiff("diff", "--cached", "--quiet", "--no-ext-diff", "--no-textconv", oldSha, "--")
                || !await CleanDiff("diff", "--quiet", "--no-ext-diff", "--no-textconv",
                    "--ignore-submodules=none", oldSha, "--"))
                return LandRecoveryCheckoutInspection.Refused("source_dirty");
            foreach (var args in new[] {
                new[] { "ls-files", "--unmerged", "-z" },
                new[] { "ls-files", "--others", "--exclude-standard", "-z" } })
            {
                var result = await RunAsync(path, args, ct);
                if (!result.Succeeded) return LandRecoveryCheckoutInspection.Refused();
                if (result.Output.Length != 0) return LandRecoveryCheckoutInspection.Refused("source_dirty");
            }
            // Git can enumerate an exposed bare repository as ignored files (V-7).
            // This census stops at .git boundaries; enclosed bare repos keep the
            // existing nested admission (V-10). Cleanup's HEAD-only heuristic is separate.
            if (WorktreeNestedRepositories.Find(path, bareOnly: true).Length != 0)
                return LandRecoveryCheckoutInspection.Refused();
            var ignored = await RunAsync(path,
                ["ls-files", "--others", "--ignored", "--exclude-standard", "-z"], ct);
            if (!ignored.Succeeded || ignored.Output.Contains('\uFFFD'))
                return LandRecoveryCheckoutInspection.Refused();
            foreach (var record in ignored.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                // Git reports an ignored independent repository as "dir/" rather than its files.
                // A terminal slash alone is not authority to bypass strict path validation.
                var repositoryDirectory = record.EndsWith('/');
                var relative = repositoryDirectory ? record[..^1] : record;
                if (relative.Length == 0 || Path.IsPathRooted(relative)
                    || relative.Split('/').Any(x => x is "" or "." or ".."))
                    return LandRecoveryCheckoutInspection.Refused();
                if (repositoryDirectory)
                {
                    var full = Path.Combine(path, relative.Replace('/', Path.DirectorySeparatorChar));
                    var admin = Path.Combine(full, ".git");
                    // File-based gitdirs and reparse paths have no authority in this narrow exception.
                    if (!Directory.Exists(admin)
                        || (File.GetAttributes(admin) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                            != FileAttributes.Directory)
                        return LandRecoveryCheckoutInspection.Refused();
                    for (var directory = full; !PathsEqual(directory, path);
                         directory = Path.GetDirectoryName(directory)!)
                        if ((File.GetAttributes(directory) & (FileAttributes.Directory | FileAttributes.ReparsePoint))
                            != FileAttributes.Directory)
                            return LandRecoveryCheckoutInspection.Refused();
                    var ignoredByRule = await RunAsync(path,
                        ["check-ignore", "--no-index", "--quiet", "--", relative], ct);
                    var tracked = await RunAsync(path,
                        ["ls-files", "--cached", "-z", "--", ":(literal)" + relative, ":(literal)" + relative + "/"], ct);
                    if (!ignoredByRule.Succeeded || !tracked.Succeeded || tracked.Output.Length != 0)
                        return LandRecoveryCheckoutInspection.Refused();
                }
                // A tracked file at this path, a tracked file below an ignored file/directory,
                // or a tracked file above an ignored child can be overwritten by reset --hard.
                if (reviewedPaths.Contains(relative) || reviewedParents.Contains(relative))
                    return LandRecoveryCheckoutInspection.Refused("source_dirty");
                for (var slash = relative.LastIndexOf('/'); slash >= 0;
                     slash = relative.LastIndexOf('/', slash - 1))
                    if (reviewedPaths.Contains(relative[..slash]))
                        return LandRecoveryCheckoutInspection.Refused("source_dirty");
            }
            var sparse = await RunAsync(path, ["config", "--bool", "core.sparseCheckout"], ct);
            if (sparse.ExitCode is not (0 or 1) || sparse.Output.Trim() == "true")
                return LandRecoveryCheckoutInspection.Refused();
            var flags = await RunAsync(path, ["ls-files", "-v", "-z"], ct);
            if (!flags.Succeeded || flags.Output.Contains('\uFFFD')
                || flags.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(x => !x.StartsWith("H ", StringComparison.Ordinal)))
                return LandRecoveryCheckoutInspection.Refused();
            var index = await RunAsync(path, ["ls-files", "--stage", "-z"], ct);
            if (!index.Succeeded || index.Output.Contains('\uFFFD')
                || index.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(x => x.StartsWith("160000 ", StringComparison.Ordinal)))
                return LandRecoveryCheckoutInspection.Refused();
            var indexModes = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var row in index.Output.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var tab = row.IndexOf('\t');
                if (tab < 0) return LandRecoveryCheckoutInspection.Refused();
                var fields = row[..tab].Split(' ');
                if (fields.Length != 3 || fields[2] != "0" || !indexModes.TryAdd(row[(tab + 1)..], fields[0]))
                    return LandRecoveryCheckoutInspection.Refused();
            }
            var tree = trees[oldSha];
            var auto = await RunAsync(path, ["config", "--get", "core.autocrlf"], ct);
            if (auto.ExitCode is not (0 or 1)) return LandRecoveryCheckoutInspection.Refused();
            var autoCrlf = auto.Output.Trim() == "true";
            if (auto.ExitCode == 0 && !autoCrlf && auto.Output.Trim() is not ("false" or "input"))
                return LandRecoveryCheckoutInspection.Refused();
            var filemode = await RunAsync(path, ["config", "--bool", "core.filemode"], ct);
            if (filemode.ExitCode is not (0 or 1)) return LandRecoveryCheckoutInspection.Refused();
            var oids = new List<string>();
            foreach (var row in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var tab = row.IndexOf('\t');
                if (tab < 0) return LandRecoveryCheckoutInspection.Refused();
                var metadata = row[..tab].Split(' ');
                if (metadata.Length != 3 || !GitObjectId.IsFull(metadata[2]))
                    return LandRecoveryCheckoutInspection.Refused();
                oids.Add(metadata[2]);
            }
            var distinctOids = oids.Distinct(StringComparer.Ordinal).ToArray();
            var batch = distinctOids.Length == 0 ? (ExitCode: 0, Output: Array.Empty<byte>())
                : await RunGitInputBytesAsync(path, ["cat-file", "--batch"],
                    Encoding.ASCII.GetBytes(string.Join('\n', distinctOids) + '\n'), ct);
            if (batch.ExitCode != 0) return LandRecoveryCheckoutInspection.Refused();
            var blobs = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            var offset = 0;
            foreach (var oid in distinctOids)
            {
                var end = Array.IndexOf(batch.Output, (byte)'\n', offset);
                if (end < 0 || end - offset > 128) return LandRecoveryCheckoutInspection.Refused();
                var header = Encoding.ASCII.GetString(batch.Output, offset, end - offset).Split(' ');
                if (header.Length != 3 || header[0] != oid || header[1] != "blob"
                    || !int.TryParse(header[2], out var size) || size < 0
                    || size > batch.Output.Length - end - 2)
                    return LandRecoveryCheckoutInspection.Refused();
                offset = end + 1;
                blobs.Add(oid, batch.Output.AsSpan(offset, size).ToArray());
                offset += size;
                if (batch.Output[offset++] != (byte)'\n') return LandRecoveryCheckoutInspection.Refused();
            }
            if (offset != batch.Output.Length) return LandRecoveryCheckoutInspection.Refused();
            foreach (var row in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                var tab = row.IndexOf('\t');
                if (tab < 0) return LandRecoveryCheckoutInspection.Refused();
                var metadata = row[..tab].Split(' ');
                if (metadata.Length != 3 || metadata[1] != "blob"
                    || metadata[0] is not ("100644" or "100755" or "120000"))
                    return LandRecoveryCheckoutInspection.Refused();
                var relative = row[(tab + 1)..];
                if (!indexModes.TryGetValue(relative, out var indexMode) || indexMode != metadata[0])
                    return LandRecoveryCheckoutInspection.Refused("source_dirty");
                if (relative.Length == 0 || Path.IsPathRooted(relative)
                    || relative.Split('/').Any(x => x is "" or "." or ".."))
                    return LandRecoveryCheckoutInspection.Refused();
                attrsByPath.TryGetValue(relative, out var attrs);
                var eol = attrs.Eol;
                var binary = attrs.Text == "unset";
                var blob = blobs[metadata[2]];
                var full = Path.Combine(path, relative.Replace('/', Path.DirectorySeparatorChar));
                var parent = Path.GetDirectoryName(full);
                while (parent is not null && !PathsEqual(parent, path))
                {
                    if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                        return LandRecoveryCheckoutInspection.Refused();
                    parent = Path.GetDirectoryName(parent);
                }
                if (metadata[0] == "120000")
                {
                    var target = new FileInfo(full).LinkTarget;
                    if (target is null || !Encoding.UTF8.GetBytes(target).AsSpan().SequenceEqual(blob))
                        return LandRecoveryCheckoutInspection.Refused("source_dirty");
                    continue;
                }
                var info = new FileInfo(full);
                if (!info.Exists || info.LinkTarget is not null)
                    return LandRecoveryCheckoutInspection.Refused("source_dirty");
                if (filemode.Output.Trim() == "true")
                {
                    if (OperatingSystem.IsWindows()) return LandRecoveryCheckoutInspection.Refused();
                    var mode = File.GetUnixFileMode(full);
                    var executable = (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
                    if (executable != (metadata[0] == "100755"))
                        return LandRecoveryCheckoutInspection.Refused("source_dirty");
                }
                // With core.filemode=false, Git deliberately ignores worktree stat bits.
                // The index mode is the authoritative checkout mode on Windows and in
                // repositories that opt out of executable-bit tracking.
                var expected = blob;
                var autoText = attrs.Text == "auto" || attrs.Text is null && autoCrlf;
                var expand = eol == "crlf" || eol is null && autoCrlf;
                // Git's auto conversion retains a blob that already contains CR bytes.
                // Expanding only its LF bytes would invent a checkout Git did not make.
                if (!binary && !blob.Contains((byte)0) && expand
                    && !(autoText && blob.Contains((byte)'\r')))
                    expected = ExpandLf(blob);
                var actual = await File.ReadAllBytesAsync(full, ct);
                if (!actual.AsSpan().SequenceEqual(expected))
                    return LandRecoveryCheckoutInspection.Refused("source_dirty");
            }
            var after = await InspectAsync(coordinates, LandInspectionScope.IdentityOnly, ct);
            return after.Accepted && after.Snapshot is { } sampled
                && sampled.CommonDirectory == before.Snapshot.CommonDirectory
                && sampled.RegisteredPath == before.Snapshot.RegisteredPath
                && sampled.GitDirectory == before.Snapshot.GitDirectory
                && sampled.SymbolicHead == before.Snapshot.SymbolicHead
                && sampled.HeadSha == before.Snapshot.HeadSha
                && sampled.BranchSha == before.Snapshot.BranchSha
                ? new LandRecoveryCheckoutInspection(true)
                : LandRecoveryCheckoutInspection.Refused("adopt_local_changed");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or System.ComponentModel.Win32Exception)
        { return LandRecoveryCheckoutInspection.Refused(); }
    }

    private static byte[] ExpandLf(byte[] input)
    {
        using var output = new MemoryStream();
        for (var i = 0; i < input.Length; i++)
        {
            if (input[i] == '\n' && (i == 0 || input[i - 1] != '\r')) output.WriteByte((byte)'\r');
            output.WriteByte(input[i]);
        }
        return output.ToArray();
    }

    // Byte-safe Git batch input. Read-only except the CARD-1432 update-ref --stdin ref deletion batch.
    // The output can contain arbitrary blob bytes; never decode it until a caller has established
    // that it is textual metadata.
    protected virtual async Task<(int ExitCode, byte[] Output)> RunGitInputBytesAsync(
        string path, IReadOnlyList<string> arguments, byte[] input, CancellationToken ct)
    {
        if (IdentityRefusal() is { } missing)
            throw new IOException(missing.Diagnostic);
        using var span = ServerGitProcess.Span("landing", arguments);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromMinutes(5));
        var start = new ProcessStartInfo("git") { WorkingDirectory = path, UseShellExecute = false,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            CreateNoWindow = true };
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        ConfigureProcess(start);
        ApplyIdentity(start);
        ServerGitProcess.DisableAutoMaintenance(start);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        // CARD-1432 D2 (Review 9e126982): the update-ref --stdin deletion batch is a mutating child like
        // every other update-ref, so it carries the same standing journal record (begin, started,
        // exited, not-started) as ExecuteProcessAsync. A server death mid-batch then stays visible
        // to the lease fence and the recover-repository-children command.
        var mutating = IsMutating(arguments);
        using var owned = mutating || OperatingSystem.IsLinux() ? CreateOwnedMarker(WriteChildLog) : null;
        if (!mutating) owned?.Apply(start);
        var journal = mutating ? await RepositoryChildJournal.BeginGitAsync(path, tag: null, start, owned, ct) : null;
        ServerGitProcess.SuppressOptionalLocks(start);
        var child = StartProcess(start, journal);
        owned?.Attach(child, WriteChildLog);
        var output = new MemoryStream();
        var disposeChild = true;
        var disposeOutput = true;
        try
        {
            var write = Task.Run(async () =>
            {
                await child.StandardInput.BaseStream.WriteAsync(input, budget.Token);
                await child.StandardInput.BaseStream.FlushAsync(budget.Token);
                child.StandardInput.Close();
            }, budget.Token);
            // The reads stay unbound so an abandoned copy completes on real EOF, not on the budget
            // token. The wait below is still budget-bound. The journal then drops only at that EOF.
            // The stdin write is not a read: git closing its input faults it with a broken pipe,
            // and that fault must not count as an unfinished descendant.
            ObserveStdinWrite(write);
            var copy = child.StandardOutput.BaseStream.CopyToAsync(output);
            var error = child.StandardError.ReadToEndAsync();
            try
            {
                if (journal is not null)
                {
                    var identified = TryReadStartIdentity(child, out var startTicks);
                    if (!identified && !child.HasExited) throw new InvalidOperationException("owned_child_identity_unavailable");
                    await journal.StartedAsync(child.Id, identified ? startTicks : null, ct);
                }
                await Task.WhenAll(copy, error).WaitAsync(budget.Token);
                await child.WaitForExitAsync(budget.Token);
            }
            catch
            {
                // Same bound as ExecuteProcessAsync: a grandchild holding a redirected pipe must not
                // outlive the budget by its own lifetime. The original failure is the one reported.
                // Only the read pipes are the drain; the stdin write is observed on its own.
                var handedOff = false;
                var drained = false;
                try
                {
                    handedOff = await ReleaseChildAsync(child, owned, journal, output, [copy, error]);
                    drained = !handedOff;
                }
                catch
                {
                    // The drain faulted before an abandon continuation existed. Leave the journal.
                    journal?.Dispose();
                }
                if (handedOff)
                {
                    disposeChild = false;
                    disposeOutput = false;
                }
                else if (drained && child.HasExited) journal?.Exited(child);
                throw;
            }
            journal?.Exited(child);
            // Both reads reached EOF and the root has exited, so the record is already gone.
            // A broken-pipe write still fails the call, as WhenAll(write, ...) did at the base.
            await write.WaitAsync(budget.Token);
            return (child.ExitCode, output.ToArray());
        }
        finally
        {
            if (disposeChild) child.Dispose();
            if (disposeOutput) output.Dispose();
        }
    }

    private async Task<LandSourceInspection> IdentityAsync(LandSourceCoordinates coordinates, string? reviewedSha, CancellationToken ct)
    {
        var common = await CommonDirectoryAsync(coordinates.RepositoryPath, ct);
        var path = await CanonicalDirectoryAsync(coordinates.WorktreePath, ct);
        if (!PathsEqual(common, await CommonDirectoryAsync(path, ct))) return new(null, "wrong_repository");
        // Mutation-authorizing identity samples must see current registrations. Editing a nested
        // admin gitdir backlink need not change the operation cache's parent stamp or entry count.
        var registrations = await ListRegistrationsAsync(coordinates.RepositoryPath, live: true, ct);
        var matching = new List<LandingRegistration>();
        foreach (var entry in registrations)
        {
            // Missing unrelated registrations are retained, never silently adopted.
            if (PathsEqual(entry.Path, path)) matching.Add(entry);
            else if (Directory.Exists(entry.Path)
                     && PathsEqual(await CanonicalDirectoryAsync(entry.Path, ct), path)) matching.Add(entry);
        }
        if (matching.Count != 1) return new(null, "registration_mismatch");
        var registered = matching[0];
        if (registered.Locked || registered.Prunable) return new(null, "registration_unavailable");
        var symbolic = await RunAsync(path, ["symbolic-ref", "-q", "HEAD"], ct);
        if (symbolic.ExitCode == 1)
        {
            // No checkout or ref write. Keep SymbolicHead empty and prove the registered tip against
            // HEAD and the branch below. A symbolic branch could alias another checkout's ref.
            if (reviewedSha is null || registered.Branch is not null || registered.Head != reviewedSha)
                return new(null, "detached_head");
            if (registrations.Any(r => r.Branch == coordinates.SourceFullRef)) return new(null, "source_checked_out");
            var alias = await RunAsync(path, ["symbolic-ref", "-q", coordinates.SourceFullRef], ct);
            if (alias.Succeeded) return new(null, "source_branch_mismatch");
            if (alias.ExitCode != 1) return new(null, "source_ref_error");
        }
        else
        {
            if (!symbolic.Succeeded) return new(null, "symbolic_head_error");
            if (symbolic.Output.Trim() != coordinates.SourceFullRef || registered.Branch != coordinates.SourceFullRef)
                return new(null, "source_branch_mismatch");
        }
        var exists = await RunAsync(path, ["show-ref", "--exists", coordinates.SourceFullRef], ct);
        if (!exists.Succeeded) return new(null, exists.ExitCode == 2 ? "source_ref_missing" : "source_ref_error");
        var branch = await RunAsync(path, ["show-ref", "--verify", "--hash", coordinates.SourceFullRef], ct);
        if (!branch.Succeeded) return new(null, "source_ref_error");
        var head = await CommitAsync(path, "HEAD", ct);
        var branchSha = await CommitAsync(path, coordinates.SourceFullRef, ct);
        if (head != branchSha || head != registered.Head || head != branch.Output.Trim()) return new(null, "source_changed");
        var gitDirectory = await CanonicalDirectoryAsync((await RequiredAsync(path,
            ["rev-parse", "--absolute-git-dir"], ct)).Trim(), ct);
        return new(new(coordinates, common, path, gitDirectory, symbolic.Output.Trim(), head, branchSha, "", ImmutableArray<string>.Empty), null);
    }

    public async Task<LandingDestination> DestinationAsync(string repository, string targetFullRef, CancellationToken ct)
        => (await ReadDestinationAsync(repository, targetFullRef, ct)).Destination;

    private async Task<(LandingDestination Destination, string Endpoint)> ReadDestinationAsync(
        string repository, string targetFullRef, CancellationToken ct)
    {
        await ValidateBranchAsync(repository, targetFullRef, ct);
        var symbolic = await RunAsync(repository, ["symbolic-ref", "-q", targetFullRef], ct);
        if (symbolic.ExitCode != 1) throw new IOException("symbolic_destination");
        var endpoint = await EndpointAsync(repository, ct);
        return (new("origin", targetFullRef, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)))), endpoint);
    }

    /// <summary><see cref="ReadDestinationAsync"/> with the push endpoint the caller has just read.</summary>
    private async Task<(LandingDestination Destination, string Endpoint)> ReadDestinationFromEndpointAsync(
        string repository, string targetFullRef, string endpoint, CancellationToken ct)
    {
        await ValidateBranchAsync(repository, targetFullRef, ct);
        var symbolic = await RunAsync(repository, ["symbolic-ref", "-q", targetFullRef], ct);
        if (symbolic.ExitCode != 1) throw new IOException("symbolic_destination");
        return (new("origin", targetFullRef, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)))), endpoint);
    }

    /// <summary>
    /// The destination re-check that precedes a remote command, returning the push endpoint it just
    /// read (null when the destination changed). The command then uses that endpoint instead of a
    /// second <c>remote get-url</c> immediately after the first: same check, one process fewer.
    /// </summary>
    private async Task<string?> ConfirmedEndpointAsync(string repository, LandingDestination destination, CancellationToken ct)
    {
        var (current, endpoint) = await ReadDestinationAsync(repository, destination.FullRef, ct);
        return current == destination ? endpoint : null;
    }

    private async Task<string> EndpointAsync(string repository, CancellationToken ct)
    {
        var result = await RequiredAsync(repository, ["remote", "get-url", "--push", "--all", "origin"], ct);
        var endpoints = result.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (endpoints.Length != 1 || endpoints[0].StartsWith('-')) throw new IOException("ambiguous_push_endpoint");
        return endpoints[0];
    }

    public virtual Task<LandingRemoteObservation> ObserveAsync(string repository, LandingDestination destination,
        string sourceSha, string observationRef, CancellationToken ct)
    {
        if (!IsOid(sourceSha) || !observationRef.StartsWith("refs/antiphon/land/", StringComparison.Ordinal))
            return Task.FromResult(new LandingRemoteObservation(null, false, "invalid_observation_identity"));
        return ObserveWithPrefixAsync(repository, destination, sourceSha, observationRef, ct);
    }

    private async Task<LandingRemoteObservation> ObserveWithPrefixAsync(string repository, LandingDestination destination,
        string sourceSha, string observationRef, CancellationToken ct)
    {
        var check = await RunAsync(repository, ["check-ref-format", observationRef], ct);
        if (!check.Succeeded) return new(null, false, "invalid_observation_ref");
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (await ConfirmedEndpointAsync(repository, destination, ct) is not { } endpoint)
                return new(null, false, "remote_configuration_changed");
            var read = await RunAsync(repository, ["ls-remote", "--refs", "--exit-code", endpoint, destination.FullRef], ct);
            if (!read.Succeeded) return new(null, false, "remote_read_failed");
            var lines = read.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var fields = lines.Length == 1 ? lines[0].TrimEnd('\r').Split('\t') : [];
            if (fields.Length != 2 || fields[1] != destination.FullRef || !IsOid(fields[0]))
                return new(null, false, "remote_response_invalid");
            if (await PinAndJudgeAsync(repository, endpoint, destination, sourceSha, observationRef, fields[0], ct)
                is { } judged)
                return judged;
        }
        return new(null, false, "remote_changed_during_confirmation");
    }

    /// <summary>
    /// Pins the advertised target tip, reads it back, re-checks the destination and judges ancestry. Null when the
    /// pin does not hold the advertised commit (the remote moved between the read and the pin): read again.
    /// </summary>
    private async Task<LandingRemoteObservation?> PinAndJudgeAsync(string repository, string endpoint,
        LandingDestination destination, string sourceSha, string observationRef, string advertised, CancellationToken ct)
    {
        // A unique immutable observation ref avoids FETCH_HEAD/shared tracking state.
        var pin = $"{observationRef}/{Guid.NewGuid():N}";
        var fetch = await PinObservationAsync(repository, endpoint, destination.FullRef, pin, advertised, ct);
        if (!fetch.Succeeded) return new(null, false, "remote_fetch_failed");
        var observed = await CommitAsync(repository, pin, ct);
        if (observed != advertised) return null;
        if (await DestinationAsync(repository, destination.FullRef, ct) != destination)
            return new(null, false, "remote_configuration_changed");
        var ancestry = await RunAsync(repository, ["merge-base", "--is-ancestor", sourceSha, observed], ct);
        return ancestry.ExitCode switch
        {
            0 => new(observed, true, null),
            1 => new(observed, false, null),
            _ => new(null, false, "remote_ancestry_error"),
        };
    }

    /// <summary>
    /// The pre-push boundary in one round trip: <c>ls-remote</c> of the source and the target together, instead of
    /// the D-8 source recheck and the target observation each reading the remote. The source is judged exactly as
    /// <see cref="RecheckSourceRemoteAsync"/> judges it (same endpoint fingerprint check, same reasons); the target
    /// is observed only when the source was accepted, and then as <see cref="ObserveAsync"/> would from the same
    /// advertisement (destination check, pin, read-back, destination re-check, ancestry). A pin that does not hold
    /// the advertised tip falls back to a full observation, which reads the remote again.
    /// </summary>
    public virtual Task<LandingPrePushObservation> ObserveSourceAndTargetAsync(string repository,
        string sourceFullRef, string expectedSourceSha, string expectedFingerprint, LandingDestination destination,
        string ancestrySha, string observationRef, CancellationToken ct)
        => ObserveSourceAndTargetAsync(repository, sourceFullRef, expectedSourceSha, expectedFingerprint, destination,
            ancestrySha, observationRef, null, ct);

    /// <inheritdoc cref="ILandingGit.ObserveSourceAndTargetAsync(string, string, string, string, LandingDestination, string, string, Func{Task}, CancellationToken)"/>
    public virtual async Task<LandingPrePushObservation> ObserveSourceAndTargetAsync(string repository,
        string sourceFullRef, string expectedSourceSha, string expectedFingerprint, LandingDestination destination,
        string ancestrySha, string observationRef, Func<Task>? beforeTarget, CancellationToken ct)
    {
        if (!sourceFullRef.StartsWith("refs/heads/", StringComparison.Ordinal) || !IsOid(expectedSourceSha))
            return new(new(null, null, "invalid_observation_identity"), null);
        if (sourceFullRef == destination.FullRef || !IsOid(ancestrySha)
            || !observationRef.StartsWith("refs/antiphon/land/", StringComparison.Ordinal))
        {
            // Not a shape one read can answer: the two separate reads decide (and refuse) as before.
            var alone = await RecheckSourceRemoteAsync(repository, sourceFullRef, expectedSourceSha, expectedFingerprint, ct);
            if (!SourceHolds(alone, expectedSourceSha, expectedFingerprint)) return new(alone, null);
            if (beforeTarget is not null) await beforeTarget();
            return new(alone, await ObserveAsync(repository, destination, ancestrySha, observationRef, ct));
        }

        string endpoint;
        try { endpoint = await EndpointAsync(repository, ct); }
        catch (IOException) { return new(new(null, null, "source_remote_endpoint_ambiguous"), null); }
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
        if (fingerprint != expectedFingerprint)
            return new(new(null, fingerprint, "source_remote_endpoint_changed"), null);

        var read = await RunAsync(repository,
            ["ls-remote", "--refs", "--exit-code", endpoint, sourceFullRef, destination.FullRef], ct);
        // --exit-code is 2 only when neither ref matched: the source is missing, as its single read would say.
        if (read.ExitCode == 2) return new(new(null, fingerprint, "source_remote_missing"), null);
        if (!read.Succeeded) return new(new(null, fingerprint, "source_remote_unreadable"), null);
        var lines = read.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t')).ToList();
        // ls-remote patterns match a ref name's tail; each line must belong to exactly one of the two refs.
        if (lines.Any(f => f.Length != 2 || TailMatches(f[1], sourceFullRef) == TailMatches(f[1], destination.FullRef)))
            return new(new(null, fingerprint, "source_remote_response_invalid"), null);
        var sourceLines = lines.Where(f => TailMatches(f[1], sourceFullRef)).ToList();
        if (sourceLines.Count == 0) return new(new(null, fingerprint, "source_remote_missing"), null);
        if (sourceLines.Count != 1 || sourceLines[0][1] != sourceFullRef || !IsOid(sourceLines[0][0]))
            return new(new(null, fingerprint, "source_remote_response_invalid"), null);
        LandingSourceRecheck source = new(sourceLines[0][0], fingerprint, null);
        if (!SourceHolds(source, expectedSourceSha, expectedFingerprint)) return new(source, null);
        if (beforeTarget is not null) await beforeTarget();

        // The target half, as the first attempt of ObserveWithPrefixAsync judges this same advertisement.
        var check = await RunAsync(repository, ["check-ref-format", observationRef], ct);
        if (!check.Succeeded) return new(source, new(null, false, "invalid_observation_ref"));
        var (current, _) = await ReadDestinationFromEndpointAsync(repository, destination.FullRef, endpoint, ct);
        if (current != destination) return new(source, new(null, false, "remote_configuration_changed"));
        var targetLines = lines.Where(f => TailMatches(f[1], destination.FullRef)).ToList();
        if (targetLines.Count == 0) return new(source, new(null, false, "remote_read_failed"));
        if (targetLines.Count != 1 || targetLines[0][1] != destination.FullRef || !IsOid(targetLines[0][0]))
            return new(source, new(null, false, "remote_response_invalid"));
        var judged = await PinAndJudgeAsync(repository, endpoint, destination, ancestrySha, observationRef,
            targetLines[0][0], ct);
        return new(source, judged ?? await ObserveWithPrefixAsync(repository, destination, ancestrySha, observationRef, ct));
    }

    private static bool TailMatches(string name, string pattern) =>
        name == pattern || name.EndsWith("/" + pattern, StringComparison.Ordinal);

    private static bool SourceHolds(LandingSourceRecheck source, string expectedSha, string expectedFingerprint) =>
        source.Accepted && source.Sha == expectedSha && source.Fingerprint == expectedFingerprint;

    /// <summary>
    /// Pins the commit a fresh <c>ls-remote</c> just advertised for <paramref name="remoteRef"/> under
    /// the unique observation ref <paramref name="pin"/>. When that commit is already in the local object
    /// store (the land pushed it, or an earlier observation fetched it) a fetch would transfer nothing
    /// and only create the pin, at three processes (fetch, upload-pack, rev-list), so the pin is created
    /// directly with a create-only <c>update-ref &lt;pin&gt; &lt;sha&gt; &lt;zero&gt;</c>. Otherwise it fetches as before.
    /// Either way the caller reads the pin back and compares it with the advertisement; the remote
    /// read (the observation itself) is the ls-remote that always precedes this.
    /// </summary>
    internal const string ObservationMessagePrefix = Antiphon.GitInProcess.GitText.ObservationMessagePrefix;

    private async Task<LandingGitResult> PinObservationAsync(string repository, string endpoint, string remoteRef,
        string pin, string advertised, CancellationToken ct)
    {
        var local = await RunAsync(repository, ["rev-parse", "--verify", advertised + "^{commit}"], ct);
        if (local.Succeeded && local.Output.Trim() == advertised)
            // The message names the observed remote ref, as the fetch's refspec did, for traces.
            return await RunAsync(repository, ["update-ref", "-m", ObservationMessagePrefix + remoteRef, pin, advertised,
                new string('0', advertised.Length)], ct);
        return await RunAsync(repository,
            ["fetch", "--no-tags", "--no-write-fetch-head", endpoint, $"{remoteRef}:{pin}"], ct);
    }

    public virtual async Task<LandingSourceObservation> ObserveSourceAsync(string repository, string sourceFullRef,
        string observationPrefix, CancellationToken ct)
    {
        if (!sourceFullRef.StartsWith("refs/heads/", StringComparison.Ordinal)
            || !observationPrefix.StartsWith("refs/antiphon/land/", StringComparison.Ordinal))
            return new(null, null, null, "invalid_observation_identity");
        var check = await RunAsync(repository, ["check-ref-format", observationPrefix + "/probe"], ct);
        if (!check.Succeeded) return new(null, null, null, "invalid_observation_ref");
        string? fingerprint;
        try { fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(await EndpointAsync(repository, ct)))); }
        catch (IOException) { return new(null, null, null, "source_remote_endpoint_ambiguous"); }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            string endpoint;
            try { endpoint = await EndpointAsync(repository, ct); }
            catch (IOException) { return new(null, null, null, "source_remote_endpoint_ambiguous"); }
            var currentFingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
            if (currentFingerprint != fingerprint)
                return new(null, null, null, "source_remote_endpoint_changed");

            var read = await RunAsync(repository, ["ls-remote", "--refs", "--exit-code", endpoint, sourceFullRef], ct);
            if (read.ExitCode == 2) return new(null, null, fingerprint, "source_remote_missing");
            if (!read.Succeeded) return new(null, null, fingerprint, "source_remote_unreadable");
            var lines = read.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var fields = lines.Length == 1 ? lines[0].TrimEnd('\r').Split('\t') : [];
            if (fields.Length != 2 || fields[1] != sourceFullRef || !IsOid(fields[0]))
                return new(null, null, fingerprint, "source_remote_response_invalid");

            var pin = $"{observationPrefix}/{Guid.NewGuid():N}";
            var pinCheck = await RunAsync(repository, ["check-ref-format", pin], ct);
            if (!pinCheck.Succeeded) return new(null, null, fingerprint, "invalid_observation_ref");
            var fetch = await PinObservationAsync(repository, endpoint, sourceFullRef, pin, fields[0], ct);
            if (!fetch.Succeeded) return new(null, null, fingerprint, "source_remote_fetch_failed");
            string observed;
            try { observed = await CommitAsync(repository, pin, ct); }
            catch (IOException) { return new(null, null, fingerprint, "source_remote_commit_invalid"); }
            if (observed != fields[0]) continue;
            try
            {
                var after = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(await EndpointAsync(repository, ct))));
                if (after != fingerprint) return new(null, null, fingerprint, "source_remote_endpoint_changed");
            }
            catch (IOException) { return new(null, null, fingerprint, "source_remote_endpoint_ambiguous"); }
            return new(observed, pin, fingerprint, null);
        }

        return new(null, null, fingerprint, "source_remote_changed_during_confirmation");
    }

    /// <summary>CARD-0642 D-6 / CARD-0688 D-8: endpoint fingerprint, then one <c>ls-remote</c>. No fetch, no pin ref:
    /// the resolver's authoritative observation already holds the reviewed objects locally.</summary>
    public virtual async Task<LandingSourceRecheck> RecheckSourceRemoteAsync(string repository, string sourceFullRef,
        string expectedSha, string expectedFingerprint, CancellationToken ct)
    {
        if (!sourceFullRef.StartsWith("refs/heads/", StringComparison.Ordinal) || !IsOid(expectedSha))
            return new(null, null, "invalid_observation_identity");
        string endpoint;
        try { endpoint = await EndpointAsync(repository, ct); }
        catch (IOException) { return new(null, null, "source_remote_endpoint_ambiguous"); }
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint)));
        if (fingerprint != expectedFingerprint) return new(null, fingerprint, "source_remote_endpoint_changed");
        var read = await RunAsync(repository, ["ls-remote", "--refs", "--exit-code", endpoint, sourceFullRef], ct);
        if (read.ExitCode == 2) return new(null, fingerprint, "source_remote_missing");
        if (!read.Succeeded) return new(null, fingerprint, "source_remote_unreadable");
        var lines = read.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var fields = lines.Length == 1 ? lines[0].TrimEnd('\r').Split('\t') : [];
        if (fields.Length != 2 || fields[1] != sourceFullRef || !IsOid(fields[0]))
            return new(null, fingerprint, "source_remote_response_invalid");
        return new(fields[0], fingerprint, null);
    }

    public virtual async Task<LandingIndexLockObservation> InspectIndexLockAsync(string checkout, CancellationToken ct)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(checkout))
                return new("", false, null, null, [], GitIndexLock.PathErrorReason);
            var result = await RunAsync(checkout,
                ["rev-parse", "--path-format=absolute", "--git-path", "index.lock"], ct);
            var path = result.Output.Trim();
            if (!result.Succeeded || path.Length == 0)
                return new(path, false, null, null, [], GitIndexLock.PathErrorReason);
            var census = GitIndexLock.CensusGitProcesses(GitProcesses);
            var observed = GitIndexLock.Observe(path, DateTime.UtcNow, census);
            return new(observed.Path, observed.Present, observed.LastWriteUtc, observed.Length,
                observed.CandidateHolders, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new("", false, null, null, [], GitIndexLock.PathErrorReason);
        }
    }

    public Task<LandingRemoteObservation> ObserveRetirementAsync(string repository, LandingDestination destination,
        string sourceSha, Guid retirementId, string pinName, CancellationToken ct)
    {
        if (!IsRetirementPinName(pinName))
            return Task.FromResult(new LandingRemoteObservation(null, false, "invalid_observation_identity"));
        return ObserveWithPrefixAsync(repository, destination, sourceSha, RetirementPrefix(retirementId) + pinName, ct);
    }

    public Task<LandingGitResult> PinRetirementAsync(string repository, Guid retirementId, string pinName, string sha, CancellationToken ct)
    {
        if (!IsRetirementPinName(pinName))
            return Task.FromResult(new LandingGitResult(1, "", "invalid_recovery_identity"));
        return PinWithPrefixAsync(repository, RetirementPrefix(retirementId) + pinName, sha, ct);
    }

    public async Task<LandingGitResult> DeleteRetirementPinAsync(string repository, Guid retirementId, string pinName, string expectedSha, CancellationToken ct)
    {
        if (!IsOid(expectedSha) || !IsRetirementPinName(pinName))
            return new(1, "", "invalid_recovery_identity");
        var recoveryRef = RetirementPrefix(retirementId) + pinName;
        return await RunAsync(repository, ["update-ref", "--no-deref", "-d", recoveryRef, expectedSha], ct);
    }

    /// <summary>
    /// CARD-1432 D-3: one <c>update-ref --stdin</c> transaction of <c>delete &lt;ref&gt; &lt;oid&gt;</c> lines,
    /// written as UTF-8 without a BOM (git rejects a BOM as whitespace before the first command and
    /// applies none of the batch). Git applies all or nothing, so one stale old value leaves every ref.
    /// </summary>
    public async Task<LandingGitResult> UpdateRefsAsync(string repository, IReadOnlyList<(string Ref, string Oid)> deletes,
        CancellationToken ct)
    {
        if (deletes.Count == 0) return new(0, "", "");
        if (IdentityRefusal() is { } identity) return identity;
        var batch = new StringBuilder();
        foreach (var (name, oid) in deletes)
        {
            if (!IsRetainedRef(name)) return new(1, "", "update_refs_foreign_namespace");
            if (!IsOid(oid)) return new(1, "", "update_refs_invalid_oid");
            batch.Append("delete ").Append(name).Append(' ').Append(oid).Append('\n');
        }
        string[] arguments = ["update-ref", "--stdin"];
        var clock = Stopwatch.StartNew();
        try
        {
            var (exit, _) = await RunGitInputBytesAsync(repository, arguments, new UTF8Encoding(false).GetBytes(batch.ToString()), ct);
            return new(exit, "", exit == 0 ? "" : $"git_exit_{exit}");
        }
        finally { Scope?.Profile.Record(arguments, clock.Elapsed); }
    }

    private static bool IsRetainedRef(string name) =>
        (name.StartsWith("refs/antiphon/land/", StringComparison.Ordinal)
            || name.StartsWith("refs/antiphon/progress/", StringComparison.Ordinal))
        && !name.Contains("..", StringComparison.Ordinal)
        && !name.EndsWith('/')
        && name.All(c => c > ' ' && c != 0x7f && c is not ('~' or '^' or ':' or '?' or '*' or '[' or '\\'));

    /// <summary>
    /// CARD-1432 G1: one <c>show-ref --verify</c> for every ref of a recheck. Git prints <c>&lt;oid&gt; &lt;ref&gt;</c>
    /// per readable ref in request order and stops at the first missing or broken one (exit 128), so the result
    /// holds exactly the refs read before it; a caller that checks in order refuses on the first absent entry, as
    /// the per-ref reads did. An empty request spawns nothing.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> ReadRefsAsync(string repository, IReadOnlyList<string> fullRefs,
        CancellationToken ct)
    {
        var shas = new Dictionary<string, string>(StringComparer.Ordinal);
        if (fullRefs.Count == 0) return shas;
        var read = await RunAsync(repository, ["show-ref", "--verify", .. fullRefs], ct);
        foreach (var line in read.Output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var space = line.IndexOf(' ');
            if (space <= 0) continue;
            var sha = line[..space];
            var name = line[(space + 1)..];
            if (IsOid(sha) && fullRefs.Contains(name, StringComparer.Ordinal)) shas[name] = sha;
        }
        return shas;
    }

    public async Task<LandingGitResult> PinAsync(string repository, string recoveryRef, string sha, CancellationToken ct)
    {
        if (!IsOid(sha) || !recoveryRef.StartsWith("refs/antiphon/land/", StringComparison.Ordinal))
            return new(1, "", "invalid_recovery_identity");
        return await PinWithPrefixAsync(repository, recoveryRef, sha, ct);
    }

    /// <summary>
    /// CARD-1432 G2: name check, commit check, then one expected-old-zero <c>update-ref</c>, which git refuses when
    /// the ref exists. Only a refusal reads the ref back (a failed commit check defers its verdict past that read,
    /// so the reasons keep their order): the same id is a repeat, another id is <c>recovery_ref_collision</c>, an
    /// unreadable ref is <c>recovery_ref_query_error</c>; after those, <c>invalid_recovery_commit</c>, then git's
    /// own refusal. A fresh pin is three processes, not five.
    /// </summary>
    private async Task<LandingGitResult> PinWithPrefixAsync(string repository, string recoveryRef, string sha, CancellationToken ct)
    {
        if (!IsOid(sha))
            return new(1, "", "invalid_recovery_identity");
        var valid = await RunAsync(repository, ["check-ref-format", recoveryRef], ct);
        if (!valid.Succeeded) return new(1, "", "invalid_recovery_ref");
        var commit = false;
        IOException? commitFault = null;
        try { commit = await CommitAsync(repository, sha, ct) == sha; }
        catch (IOException ex) { commitFault = ex; }
        var created = commit
            ? await RunAsync(repository, ["update-ref", recoveryRef, sha, new string('0', sha.Length)], ct)
            : null;
        if (created is { Succeeded: true }) return created;
        var existing = await RunAsync(repository, ["show-ref", "--verify", "--hash", recoveryRef], ct);
        if (existing.Succeeded)
            return existing.Output.Trim() == sha ? new(0, "", "") : new(1, "", "recovery_ref_collision");
        // show-ref --verify uses 128 for a missing named ref, so use --exists (Git >= 2.43)
        // to distinguish absence (2) from a lookup error (1).
        var existence = await RunAsync(repository, ["show-ref", "--exists", recoveryRef], ct);
        if (existence.ExitCode != 2) return new(1, "", "recovery_ref_query_error");
        if (commitFault is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(commitFault);
        return created ?? new(1, "", "invalid_recovery_commit");
    }

    public async Task<LandingGitResult> PushAsync(string repository, LandingDestination destination, string sha, CancellationToken ct)
    {
        if (!IsOid(sha)) return new(1, "", "invalid_push_commit");
        if (IdentityRefusal() is { } identity) return identity;
        if (PushCredentialRefusal() is { } missing) return missing;
        if (await ConfirmedEndpointAsync(repository, destination, ct) is not { } endpoint)
            return new(1, "", "remote_configuration_changed");
        return await RunAsync(repository, ["push", endpoint, $"{sha}:{destination.FullRef}"], ct);
    }

    public async Task<LandingGitResult> PushOwnedAsync(string repository, LandingDestination destination, string sha,
        Func<int, long, CancellationToken, Task> started, CancellationToken ct)
    {
        if (!IsOid(sha)) return new(1, "", "invalid_push_commit");
        if (IdentityRefusal() is { } identity) return identity;
        if (PushCredentialRefusal() is { } missing) return missing;
        if (await ConfirmedEndpointAsync(repository, destination, ct) is not { } endpoint)
            return new(1, "", "remote_configuration_changed");
        return await RunOwnedAsync(repository, ["push", endpoint, $"{sha}:{destination.FullRef}"], started, ct);
    }

    public virtual async Task<LandingGitResult> PushSourceOwnedAsync(string repository, string sourceFullRef,
        string sha, string? expectedRemoteSha, string expectedFingerprint,
        Func<int, long, CancellationToken, Task> started, CancellationToken ct)
    {
        if (!sourceFullRef.StartsWith("refs/heads/", StringComparison.Ordinal) || !IsOid(sha)
            || expectedRemoteSha is not null && !IsOid(expectedRemoteSha))
            return new(1, "", "invalid_source_push_identity");
        if (IdentityRefusal() is { } identity) return identity;
        if (PushCredentialRefusal() is { } missing) return missing;
        var (destination, endpoint) = await ReadDestinationAsync(repository, sourceFullRef, ct);
        if (destination.Fingerprint != expectedFingerprint)
            return new(1, "", "source_remote_endpoint_changed");
        return await RunOwnedAsync(repository,
            ["push", endpoint, $"--force-with-lease={sourceFullRef}:{expectedRemoteSha ?? ""}",
                $"{sha}:{sourceFullRef}"], started, ct);
    }

    /// <summary>
    /// CARD-0824 S2 (B-2). The leased origin delete: <c>push &lt;endpoint&gt; --force-with-lease=&lt;ref&gt;:&lt;sha&gt; :&lt;ref&gt;</c>, after
    /// the same endpoint fingerprint check as <see cref="RecheckSourceRemoteAsync"/>. A branch that moved refuses.
    /// </summary>
    public virtual async Task<LandingGitResult> DeleteSourceBranchAsync(string repository, string sourceFullRef,
        string expectedRemoteSha, string expectedFingerprint, CancellationToken ct)
    {
        if (!sourceFullRef.StartsWith("refs/heads/", StringComparison.Ordinal) || !IsOid(expectedRemoteSha))
            return new(1, "", "invalid_source_delete_identity");
        if (IdentityRefusal() is { } identity) return identity;
        if (PushCredentialRefusal() is { } missing) return missing;
        string endpoint;
        try { endpoint = await EndpointAsync(repository, ct); }
        catch (IOException) { return new(1, "", "source_remote_endpoint_ambiguous"); }
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))) != expectedFingerprint)
            return new(1, "", "source_remote_endpoint_changed");
        return await RunAsync(repository,
            ["push", endpoint, $"--force-with-lease={sourceFullRef}:{expectedRemoteSha}", ":" + sourceFullRef], ct);
    }

    /// <summary>
    /// CARD-0824 S2. A fresh containment read at deletion time: endpoint fingerprint, one <c>ls-remote</c> of the target,
    /// a fetch of its objects that writes no ref and no FETCH_HEAD, then <c>merge-base --is-ancestor</c>. Never a
    /// cached observation; an error is a reason, never containment.
    /// </summary>
    public virtual async Task<LandingRemoteObservation> ConfirmTargetContainsAsync(string repository, string targetFullRef,
        string sha, string expectedFingerprint, CancellationToken ct)
    {
        if (!targetFullRef.StartsWith("refs/heads/", StringComparison.Ordinal) || !IsOid(sha))
            return new(null, false, "invalid_observation_identity");
        if (IdentityRefusal() is { } identity) return new(null, false, identity.Diagnostic);
        if (PushCredentialRefusal() is { } missing) return new(null, false, missing.Diagnostic);
        string endpoint;
        try { endpoint = await EndpointAsync(repository, ct); }
        catch (IOException) { return new(null, false, "remote_endpoint_ambiguous"); }
        if (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(endpoint))) != expectedFingerprint)
            return new(null, false, "remote_configuration_changed");
        var read = await RunAsync(repository, ["ls-remote", "--refs", "--exit-code", endpoint, targetFullRef], ct);
        if (read.ExitCode == 2) return new(null, false, "target_remote_missing");
        if (!read.Succeeded) return new(null, false, "remote_read_failed");
        var lines = read.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var fields = lines.Length == 1 ? lines[0].TrimEnd('\r').Split('\t') : [];
        if (fields.Length != 2 || fields[1] != targetFullRef || !IsOid(fields[0]))
            return new(null, false, "remote_response_invalid");
        var fetch = await RunAsync(repository, ["fetch", "--no-tags", "--no-write-fetch-head", endpoint, targetFullRef], ct);
        if (!fetch.Succeeded) return new(null, false, "remote_fetch_failed");
        var ancestry = await RunAsync(repository, ["merge-base", "--is-ancestor", sha, fields[0]], ct);
        return ancestry.ExitCode switch
        {
            0 => new(fields[0], true, null),
            1 => new(fields[0], false, null),
            _ => new(null, false, "remote_ancestry_error"),
        };
    }

    /// <summary>
    /// CARD-0824 S2 (B-3 step 7). Deletes <c>refs/remotes/origin/&lt;b&gt;</c> with its old value when it is at, or behind,
    /// <paramref name="expectedSha"/>; absent is success. <c>refs/heads/&lt;b&gt;</c> is never touched here.
    /// </summary>
    public virtual async Task<LandingGitResult> DeleteTrackingRefAsync(string repository, string sourceFullRef,
        string expectedSha, CancellationToken ct)
    {
        if (!sourceFullRef.StartsWith("refs/heads/", StringComparison.Ordinal) || !IsOid(expectedSha))
            return new(1, "", "invalid_tracking_identity");
        var tracking = "refs/remotes/origin/" + sourceFullRef["refs/heads/".Length..];
        var exists = await RunAsync(repository, ["show-ref", "--exists", tracking], ct);
        if (exists.ExitCode == 2) return new(0, "", "tracking_absent");
        if (!exists.Succeeded) return new(1, "", "tracking_ref_query_error");
        var read = await RunAsync(repository, ["rev-parse", "--verify", "-q", tracking], ct);
        var value = read.Output.Trim();
        if (!read.Succeeded || !IsOid(value)) return new(1, "", "tracking_ref_unreadable");
        if (value != expectedSha)
        {
            var ancestry = await RunAsync(repository, ["merge-base", "--is-ancestor", value, expectedSha], ct);
            if (ancestry.ExitCode != 0) return new(1, "", "tracking_ref_not_published");
        }
        var deleted = await RunAsync(repository, ["update-ref", "-d", tracking, value], ct);
        return deleted.Succeeded ? deleted : new(1, deleted.Output, "tracking_ref_moved");
    }

    internal async Task<string> CommitAsync(string repository, string revision, CancellationToken ct)
    {
        var sha = (await RequiredAsync(repository, ["rev-parse", "--verify", $"{revision}^{{commit}}"], ct)).Trim();
        if (!IsOid(sha)) throw new IOException("invalid_commit");
        return sha;
    }

    private async Task ValidateBranchAsync(string repository, string fullRef, CancellationToken ct)
    {
        if (!fullRef.StartsWith("refs/heads/", StringComparison.Ordinal) || fullRef[11..].StartsWith('-'))
            throw new ArgumentException("invalid_branch");
        var valid = await RunAsync(repository, ["check-ref-format", fullRef], ct);
        if (!valid.Succeeded)
        {
            if (valid.ExitCode == 128)
            {
                var template = LandCommandDiagnostic.CommandTemplate(["check-ref-format"]);
                throw new LandingGitCommandException(template, valid.ExitCode, $"git_exit_{valid.ExitCode}");
            }
            throw new ArgumentException("invalid_branch");
        }
    }

    private async Task<string> RequiredAsync(string repository, IReadOnlyList<string> args, CancellationToken ct)
    {
        var result = await RunAsync(repository, args, ct);
        if (!result.Succeeded)
        {
            var template = LandCommandDiagnostic.CommandTemplate(args);
            if (string.IsNullOrEmpty(template)) throw new IOException(result.Diagnostic);
            throw new LandingGitCommandException(template, result.ExitCode, $"git_exit_{result.ExitCode}");
        }
        return result.Output;
    }

    internal static bool IsOid(string value) => Antiphon.GitInProcess.GitText.IsOid(value);

    internal static string RetirementPrefix(Guid retirementId) =>
        $"refs/antiphon/retirement/{retirementId:N}/";

    internal static bool IsRetirementPinName(string pinName) =>
        pinName is "source" or "target" or "cleanup-observed" or "target-before";

    internal static bool PathsEqual(string left, string right) => Antiphon.GitInProcess.GitText.PathsEqual(left, right);

    internal static IReadOnlyList<LandingRegistration> ParseRegistrations(string text)
    {
        var rows = new List<LandingRegistration>();
        string? path = null, branch = null, head = null;
        var locked = false;
        var prunable = false;
        var fieldsSeen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in text.Split('\0'))
        {
            if (field.Length == 0)
            {
                if (fieldsSeen.Count != 0)
                {
                    if (string.IsNullOrEmpty(path) || (fieldsSeen.Contains("bare")
                        ? head is not null || branch is not null || fieldsSeen.Contains("detached")
                        : head is null || !IsOid(head) || (branch is null) == !fieldsSeen.Contains("detached")))
                        throw new IOException("registration_parse_error");
                    rows.Add(new(path, branch, head, locked, prunable));
                }
                path = branch = head = null;
                locked = prunable = false;
                fieldsSeen.Clear();
                continue;
            }
            var key = field.Split(' ', 2)[0];
            if (!fieldsSeen.Add(key) || (key != "worktree" && path is null))
                throw new IOException("registration_parse_error");
            if (field.StartsWith("worktree ", StringComparison.Ordinal)) path = field[9..];
            else if (field.StartsWith("branch ", StringComparison.Ordinal)) branch = field[7..];
            else if (field.StartsWith("HEAD ", StringComparison.Ordinal)) head = field[5..];
            else if (field == "locked" || field.StartsWith("locked ", StringComparison.Ordinal)) locked = true;
            else if (field == "prunable" || field.StartsWith("prunable ", StringComparison.Ordinal)) prunable = true;
            else if (field is not ("detached" or "bare")) throw new IOException("registration_parse_error");
        }
        if (path is not null) throw new IOException("registration_truncated");
        if (rows.Count == 0) throw new IOException("registration_empty");
        return rows;
    }
}
