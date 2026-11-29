using Antiphon.GitApi;
using Antiphon.GitInProcess;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Antiphon.Server.Application.Dtos;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// Workspace Git reads and writes. Eligible reads can be answered in process; Git handles
/// discovery and any unanswered command. The files UI can degrade to "no git info".
/// </summary>
public class GitWorkspaceService
{
    // The direct-construction test seam needs a process-wide default, while DI supplies the
    // configured singleton gate in production.
    private static readonly GitProcessGate SharedGate = new();
    private readonly ILogger<GitWorkspaceService> _logger;
    private readonly GitProcessGate _gate;
    private readonly GitSettings _settings;
    private readonly CardFileBoardLookup? _cardFiles;
    private readonly CardFilePreCommitSweep? _preCommit;
    private readonly GitRepositoryProbeCache _repositoryProbes;

    internal Func<string, string?> WindowsProbeIdentityResolver
    {
        set => _repositoryProbes.WindowsIdentityResolver = value;
    }

    public GitWorkspaceService(
        ILogger<GitWorkspaceService> logger,
        GitProcessGate? gate = null,
        IOptions<GitSettings>? settings = null,
        CardFileBoardLookup? cardFiles = null,
        CardFilePreCommitSweep? preCommit = null,
        TimeProvider? timeProvider = null)
    {
        _logger = logger;
        _gate = gate ?? SharedGate;
        _settings = settings?.Value ?? new GitSettings();
        _cardFiles = cardFiles;
        _preCommit = preCommit;
        _repositoryProbes = new(timeProvider ?? TimeProvider.System);
    }

    public sealed record GitChange(string Path, GitFileStatus Status, string? OldPath);

    /// <summary>Exact read-only remote advertisement; never imports objects or writes a pin.</summary>
    internal async Task<string?> ObserveRefReadOnlyAsync(string repository, string fullRef, string? fingerprint, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fingerprint) || !fullRef.StartsWith("refs/heads/", StringComparison.Ordinal)) return null;
        var (code, output, _) = await RunReadOnlyAsync(repository, ct, "remote", "get-url", "--push", "--all", "origin");
        var urls = output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (code != 0 || urls.Length != 1 || urls[0].StartsWith('-') || urls[0].Any(char.IsControl)
            || !string.Equals(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(urls[0]))), fingerprint, StringComparison.OrdinalIgnoreCase)) return null;
        var (read, advertised, _) = await RunReadOnlyAsync(repository, ct, "ls-remote", "--refs", "--exit-code", urls[0], fullRef);
        if (read != 0) return null;
        var lines = advertised.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length != 1) return null;
        var fields = lines[0].Split('\t');
        if (fields.Length != 2 || fields[1] != fullRef || !GitObjectId.IsFull(fields[0])) return null;
        var (after, afterOutput, _) = await RunReadOnlyAsync(repository, ct, "remote", "get-url", "--push", "--all", "origin");
        return after == 0 && afterOutput.TrimEnd('\r', '\n') == urls[0] ? fields[0] : null;
    }

    internal async Task<IReadOnlyList<GitChange>?> GetCommittedChangesAsync(string repository, string baseline,
        string sha, CancellationToken ct)
    {
        if (!GitObjectId.IsFull(baseline) || !GitObjectId.IsFull(sha)) return null;
        var (code, output, _) = await RunReadOnlyAsync(repository, ct, "diff", "--name-status", "-z", "--find-renames", baseline, sha, "--");
        if (code != 0) return null;
        var records = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var changes = new List<GitChange>();
        for (var i = 0; i < records.Length;)
        {
            if (i + 1 >= records.Length) return null;
            var status = records[i++]; var path = records[i++]; string? old = null;
            if (status[0] is 'R' or 'C')
            {
                if (i >= records.Length) return null;
                old = path; path = records[i++];
            }
            changes.Add(new(path, status[0] switch { 'A' => GitFileStatus.Added, 'D' => GitFileStatus.Deleted,
                'R' or 'C' => GitFileStatus.Renamed, _ => GitFileStatus.Modified }, old));
        }
        return changes;
    }

    internal async Task<string?> GetCommittedModeAsync(string repository, string relative, string sha, CancellationToken ct)
    {
        if (!GitObjectId.IsFull(sha)) return null;
        var (code, output, _) = await RunReadOnlyAsync(repository, ct, "--literal-pathspecs", "ls-tree", "-z", sha, "--", relative);
        if (code != 0) return null;
        var entries = output.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length != 1) return null;
        var tab = entries[0].IndexOf('\t');
        if (tab < 0 || entries[0][(tab + 1)..] != relative) return null;
        var header = entries[0][..tab].Split(' ');
        return header.Length == 3 && header[1] == "blob" ? header[0] : null;
    }

    public async Task<bool> IsRepositoryAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, _) = await ProbeRepositoryAsync(workingDirectory, refresh: false, ct, "rev-parse", "--is-inside-work-tree");
        return code == 0 && stdout.Trim() == "true";
    }

    public enum RepositoryInspection { Worktree, NotWorktree, Unavailable }

    /// <summary>Distinguishes Git's explicit negative from a failed prerequisite inspection.</summary>
    public async Task<RepositoryInspection> InspectRepositoryAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, stderr) = await ProbeRepositoryAsync(workingDirectory, refresh: true, ct, "rev-parse", "--is-inside-work-tree");
        if (code == 0 && stdout.Trim() == "true") return RepositoryInspection.Worktree;
        if (code == 0 && stdout.Trim() == "false") return RepositoryInspection.NotWorktree;
        if (GitRepositoryProbeCache.IsAbsent(code, stderr))
            return RepositoryInspection.NotWorktree;
        return RepositoryInspection.Unavailable;
    }

    /// <summary>The checkout root for a directory, or null when git cannot resolve one.</summary>
    public Task<string?> GetRepoToplevelAsync(string workingDirectory, CancellationToken ct) =>
        GetRepoToplevelAsync(workingDirectory, refresh: false, ct);

    internal async Task<string?> GetRepoToplevelAsync(string workingDirectory, bool refresh, CancellationToken ct)
    {
        var (code, stdout, _) = await ProbeRepositoryAsync(workingDirectory, refresh, ct, "rev-parse", "--show-toplevel");
        var toplevel = stdout.Trim();
        return code == 0 && toplevel.Length > 0 ? Path.GetFullPath(toplevel) : null;
    }

    /// <summary>Fresh custody inspection. A failed Git command is unavailable, not proof of absence.</summary>
    internal async Task<(RepositoryInspection Inspection, string? Root)> InspectRepositoryRootAsync(
        string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, stderr) = await ProbeRepositoryAsync(workingDirectory, refresh: true, ct,
            "rev-parse", "--show-toplevel");
        var toplevel = stdout.Trim();
        if (code == 0 && Path.IsPathFullyQualified(toplevel))
            return (RepositoryInspection.Worktree, Path.GetFullPath(toplevel));
        return GitRepositoryProbeCache.IsAbsent(code, stderr)
            ? (RepositoryInspection.NotWorktree, null)
            : (RepositoryInspection.Unavailable, null);
    }

    /// <summary>Proves custody for the named report or bundle files before opening any of them.</summary>
    internal async Task<bool> HasArtifactCustodyAsync(string directory, IReadOnlyList<string> names, CancellationToken ct)
    {
        if (!Path.IsPathFullyQualified(directory)
            || names.Any(name => name is "" or "." or ".." || Path.GetFileName(name) != name))
            return false;

        directory = Path.GetFullPath(directory);
        string? existing = null;
        for (var current = directory; current is not null; current = Path.GetDirectoryName(current))
        {
            var attributes = new FileInfo(current).Attributes;
            if (attributes == (FileAttributes)(-1)) continue;
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                return false;
            existing ??= current;
        }
        if (existing is null) return false;

        var files = names.Select(name => Path.Combine(directory, name)).ToArray();
        foreach (var file in files)
        {
            var attributes = new FileInfo(file).Attributes;
            if (attributes != (FileAttributes)(-1)
                && (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                return false;
        }

        var (inspection, top) = await InspectRepositoryRootAsync(existing, ct);
        if (inspection == RepositoryInspection.Unavailable) return false;
        if (top is null) return true;

        var paths = files.Select(file => Path.GetRelativePath(top, file).Replace('\\', '/')).ToArray();
        if (paths.Any(path => path == ".." || path.StartsWith("../", StringComparison.Ordinal) || Path.IsPathRooted(path)))
            return false;
        // Git's literal pathspec remains case-sensitive even when the checkout aliases case.
        var literal = OperatingSystem.IsWindows() ? ":(icase,literal)" : ":(literal)";
        var pathspecs = paths.Select(path => literal + path);
        var (trackedCode, tracked, _) = await RunReadOnlyAsync(top, ct, ["ls-files", "-z", "--", .. pathspecs]);
        if (trackedCode != 0 || tracked.Length != 0) return false;

        foreach (var path in paths)
        {
            var (ignored, _, _) = await RunReadOnlyAsync(top, ct, "check-ignore", "--no-index", "-q", "--", path);
            if (ignored != 0) return false;
        }
        return true;
    }

    private async Task<(int Code, string Stdout, string Stderr)> ProbeRepositoryAsync(
        string directory, bool refresh, CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        if (refresh)
        {
            _repositoryProbes.Invalidate(directory);
            return await RunAsync(directory, ct, args);
        }

        var observed = await _repositoryProbes.ObserveAsync(directory, ct);
        if (_repositoryProbes.IsKnownAbsent(observed))
            return (128, "", GitRepositoryProbeCache.AbsentMessage);

        var result = await RunAsync(directory, ct, args);
        if (GitRepositoryProbeCache.IsAbsent(result.Code, result.Stderr))
            _repositoryProbes.Record(observed);
        return result;
    }

    /// <summary>The origin URL for a checkout, or null when no origin is configured.</summary>
    public async Task<string?> GetOriginUrlAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "remote", "get-url", "origin");
        var origin = stdout.Trim();
        return code == 0 && origin.Length > 0 ? origin : null;
    }

    public sealed record GitStrictList<T>(bool Succeeded, IReadOnlyList<T> Items, int ExitCode, string? Error = null);

    /// <summary>Working tree + index changes vs HEAD (porcelain v1 -z), untracked included.</summary>
    public async Task<IReadOnlyList<GitChange>> GetChangesAsync(string workingDirectory, CancellationToken ct)
    {
        var strict = await TryGetChangesAsync(workingDirectory, ct);
        return strict.Items;
    }

    /// <summary>CARD-0499. Failures stay failures; the Files UI wrappers still swallow via <see cref="GetChangesAsync"/>.</summary>
    public virtual async Task<GitStrictList<GitChange>> TryGetChangesAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(
            workingDirectory, ct, "status", "--porcelain", "-z", "--untracked-files=all");
        if (code != 0)
        {
            _logger.LogDebug("git status failed in {Dir}: {Err}", workingDirectory, stderr);
            return new(false, [], code);
        }

        // Git reports paths relative to the REPO ROOT; when the workspace is a SUBDIRECTORY of
        // the repo (live miss 2026-07-29: agents/family inside the ClaudeBot repo — every file
        // rendered empty because "sites/x.md" resolved against the workspace), re-relativize
        // paths under the workspace and return paths elsewhere in the repo as absolute.
        var (prefixCode, prefixOut, _) = await RunAsync(workingDirectory, ct, "rev-parse", "--show-prefix");
        var prefix = prefixCode == 0 ? prefixOut.Trim() : "";
        var (topCode, topOut, _) = await RunAsync(workingDirectory, ct, "rev-parse", "--show-toplevel");
        var toplevel = topCode == 0 ? topOut.Trim() : workingDirectory.Replace('\\', '/');

        var changes = new List<GitChange>();
        var records = stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            if (record.Length < 4)
                continue;
            var index = record[0];
            var work = record[1];
            var path = record[3..];

            string? oldPath = null;
            if (index is 'R' or 'C' && i + 1 < records.Length)
            {
                // Renames/copies emit the ORIGINAL path as the next NUL-separated record.
                oldPath = records[++i];
            }

            changes.Add(new GitChange(Rebase(path), Classify(index, work), oldPath is null ? null : Rebase(oldPath)));
        }
        return new(true, changes, 0);

        string Rebase(string repoRelative) =>
            prefix.Length == 0 ? repoRelative
            : repoRelative.StartsWith(prefix, StringComparison.Ordinal) ? repoRelative[prefix.Length..]
            : $"{toplevel}/{repoRelative}";
    }

    /// <summary>
    /// Working tree changes vs an arbitrary base commit — committed AND uncommitted differences
    /// combined (git diff &lt;base&gt;), plus untracked files from status. This is the "changes since
    /// commit X" view; with base=HEAD it degenerates to <see cref="GetChangesAsync"/> semantics.
    /// </summary>
    public async Task<IReadOnlyList<GitChange>> GetChangesSinceAsync(
        string workingDirectory, string baseCommit, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(
            workingDirectory, ct, "diff", "--name-status", "-z", "--find-renames", baseCommit);
        if (code != 0)
        {
            _logger.LogDebug("git diff {Base} failed in {Dir}: {Err}", baseCommit, workingDirectory, stderr);
            return [];
        }

        var (prefixCode, prefixOut, _) = await RunAsync(workingDirectory, ct, "rev-parse", "--show-prefix");
        var prefix = prefixCode == 0 ? prefixOut.Trim() : "";
        var (topCode, topOut, _) = await RunAsync(workingDirectory, ct, "rev-parse", "--show-toplevel");
        var toplevel = topCode == 0 ? topOut.Trim() : workingDirectory.Replace('\\', '/');

        string Rebase(string repoRelative) =>
            prefix.Length == 0 ? repoRelative
            : repoRelative.StartsWith(prefix, StringComparison.Ordinal) ? repoRelative[prefix.Length..]
            : $"{toplevel}/{repoRelative}";

        // -z --name-status records: STATUS \0 path \0 (renames/copies: STATUS \0 old \0 new \0).
        var changes = new List<GitChange>();
        var records = stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var i = 0;
        while (i + 1 < records.Length)
        {
            var status = records[i++];
            var path = records[i++];
            string? oldPath = null;
            if ((status[0] == 'R' || status[0] == 'C') && i < records.Length)
            {
                oldPath = path;
                path = records[i++];
            }
            changes.Add(new GitChange(
                Rebase(path),
                status[0] switch
                {
                    'A' => GitFileStatus.Added,
                    'D' => GitFileStatus.Deleted,
                    'R' or 'C' => GitFileStatus.Renamed,
                    _ => GitFileStatus.Modified,
                },
                oldPath is null ? null : Rebase(oldPath)));
        }

        // git diff never lists untracked files — union them in from status.
        var known = new HashSet<string>(changes.Select(c => c.Path), StringComparer.OrdinalIgnoreCase);
        foreach (var change in await GetChangesAsync(workingDirectory, ct))
        {
            if (change.Status == GitFileStatus.Untracked && !known.Contains(change.Path))
                changes.Add(change);
        }
        return changes;
    }

    /// <summary>The file's content at HEAD, or null when it doesn't exist there (new file / no repo).</summary>
    public Task<string?> GetHeadContentAsync(string workingDirectory, string relativePath, CancellationToken ct)
        => GetContentAtAsync(workingDirectory, relativePath, "HEAD", ct);

    /// <summary>The file's content at an arbitrary commit, or null when it doesn't exist there.</summary>
    public async Task<string?> GetContentAtAsync(
        string workingDirectory, string relativePath, string gitRef, CancellationToken ct)
    {
        // ref:./path is CWD-relative; a bare ref:path is repo-ROOT-relative and breaks for
        // workspaces that are subdirectories of the repo.
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "show", $"{gitRef}:./{relativePath}");
        return code == 0 ? stdout : null;
    }

    /// <summary>Read a committed blob without decoding or normalizing its bytes.</summary>
    public virtual async Task<long?> GetContentLengthAtAsync(
        string workingDirectory, string relativePath, string gitRef, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "cat-file", "-s",
            $"{gitRef}:./{relativePath}");
        return code == 0 && long.TryParse(stdout.Trim(), out var length) && length >= 0
            ? length
            : null;
    }

    /// <summary>Read a committed blob without decoding or normalizing its bytes.</summary>
    public virtual async Task<byte[]?> GetContentBytesAtAsync(
        string workingDirectory, string relativePath, string gitRef, long maxBytes, CancellationToken ct)
    {
        // A regular blob at a full commit id is read in process (git's bytes, no child), the size bound kept.
        if (InProcessReadsEligible()
            && Antiphon.GitInProcess.InProcessGitReads.TryShowBlobBytes(workingDirectory, $"{gitRef}:./{relativePath}", maxBytes, out var shown))
        {
            ct.ThrowIfCancellationRequested();
            return shown;
        }
        Process? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _settings.ExecutableName,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("show");
            psi.ArgumentList.Add($"{gitRef}:./{relativePath}");
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            ServerGitProcess.DisableAutoMaintenance(psi);
            using var span = ServerGitProcess.Span("workspace", ["show"]);
            using var lease = await _gate.EnterAsync(ct);
            process = Process.Start(psi);
            if (process is null)
                return null;
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds)));
            await using var output = new MemoryStream();
            var error = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            var buffer = new byte[64 * 1024];
            int read;
            while ((read = await process.StandardOutput.BaseStream.ReadAsync(buffer, timeoutCts.Token)) != 0)
            {
                if (read > maxBytes - output.Length)
                {
                    TryKill(process);
                    return null;
                }
                await output.WriteAsync(buffer.AsMemory(0, read), timeoutCts.Token);
            }
            await Task.WhenAll(error, process.WaitForExitAsync(timeoutCts.Token));
            return process.ExitCode == 0 ? output.ToArray() : null;
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (ct.IsCancellationRequested)
                throw;
            return null;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            TryKill(process);
            return null;
        }
        finally
        {
            process?.Dispose();
        }
    }

    /// <summary>Unified diff of the file vs a base commit (default HEAD); null on failure/no repo.</summary>
    public async Task<string?> GetDiffAsync(
        string workingDirectory, string relativePath, CancellationToken ct, string baseRef = "HEAD")
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "diff", baseRef, "--", relativePath);
        return code == 0 ? stdout : null;
    }

    /// <summary>Current HEAD commit sha, or null (no repo / unborn branch).</summary>
    public async Task<string?> GetHeadShaAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "rev-parse", "HEAD");
        return code == 0 ? stdout.Trim() : null;
    }

    /// <summary>Resolve a ref/short sha to the full commit sha, or null when it doesn't exist.</summary>
    public async Task<string?> ResolveCommitAsync(string workingDirectory, string gitRef, CancellationToken ct)
    {
        try { return await Open(workingDirectory).ResolveCommitAsync(gitRef, ct); }
        catch (GitCommandException) { return null; }
    }

    /// <summary>True when the commit exists and is an ancestor of (or equal to) HEAD.</summary>
    public async Task<bool> IsInHistoryAsync(string workingDirectory, string sha, CancellationToken ct)
    {
        try { return await Open(workingDirectory).IsAncestorAsync(sha, "HEAD", ct); }
        catch (GitCommandException) { return false; }
    }

    /// <summary>The newest commit on HEAD's history at or before the given time, or null.</summary>
    public async Task<string?> GetLastCommitBeforeAsync(
        string workingDirectory, DateTime utcTimestamp, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(
            workingDirectory, ct, "rev-list", "-1", $"--before={utcTimestamp:yyyy-MM-ddTHH:mm:ssZ}", "HEAD");
        var sha = stdout.Trim();
        return code == 0 && sha.Length > 0 ? sha : null;
    }

    /// <summary>
    /// Committer date of a commit, in UTC, or null when it doesn't exist. Committer rather than
    /// author date: this answers "when did this land on the branch", which is what a baseline cuts
    /// on, and it matches <see cref="GetLastCommitBeforeAsync"/> (git rev-list --before is
    /// committer-dated too). On a rebase-always repo the two differ, so the choice is load-bearing.
    /// </summary>
    public async Task<DateTime?> GetCommitDateAsync(string workingDirectory, string sha, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "show", "-s", "--format=%cI", sha);
        if (code != 0)
            return null;
        return DateTimeOffset.TryParse(
            stdout.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var when)
            ? when.UtcDateTime
            : null;
    }

    public sealed record GitCommit(string Sha, string ShortSha, string Author, DateTime Date, string Subject);

    /// <summary>Recent commits on HEAD, newest first.</summary>
    public async Task<IReadOnlyList<GitCommit>> GetRecentCommitsAsync(
        string workingDirectory, int limit, CancellationToken ct)
    {
        var strict = await TryGetRecentCommitsAsync(workingDirectory, limit, ct);
        return strict.Items;
    }

    /// <summary>CARD-0499. Failures stay failures; the Files UI wrappers still swallow via <see cref="GetRecentCommitsAsync"/>.</summary>
    public virtual async Task<GitStrictList<GitCommit>> TryGetRecentCommitsAsync(
        string workingDirectory, int limit, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(
            workingDirectory, ct, "log", $"-{limit}", "--format=%H%x00%h%x00%an%x00%aI%x00%s%x01");
        return code != 0 ? new(false, [], code) : new(true, ParseCommits(stdout), 0);
    }

    /// <summary>Records written by the shared <c>%H %h %an %aI %s</c> format above.</summary>
    private static IReadOnlyList<GitCommit> ParseCommits(string stdout)
    {
        var commits = new List<GitCommit>();
        foreach (var record in stdout.Split('\x01', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.TrimStart('\n', '\r').Split('\0');
            if (fields.Length < 5)
                continue;
            if (!DateTimeOffset.TryParse(fields[3], out var date))
                continue;
            commits.Add(new GitCommit(fields[0], fields[1], fields[2], date.UtcDateTime, fields[4]));
        }
        return commits;
    }

    /// <summary>
    /// Commits whose message cites <paramref name="needle"/>, newest first. Null — never an empty
    /// list — when git could not answer, so a caller can tell "nothing cites this card" apart from
    /// "there was no repo to ask".
    /// </summary>
    /// <remarks>
    /// The needle is a LITERAL (a card identifier), but the search is an anchored extended regex
    /// rather than <c>--fixed-strings</c>, because a substring search for <c>CARD-0067</c> also
    /// matches <c>CARD-00670</c> — and the correlation this feeds has no foreign key behind it to
    /// catch the false positive. The literal is escaped into the pattern, so nothing a caller can
    /// name is interpreted as syntax.
    ///
    /// <para>Git greps the WHOLE message, so a commit citing the card only in its body counts —
    /// which is why the boundary has to live in the pattern rather than in a post-filter over
    /// subjects.</para>
    ///
    /// <para>Read-only by construction — see <see cref="RunReadOnlyAsync"/>.</para>
    /// </remarks>
    public async Task<IReadOnlyList<GitCommit>?> ListCommitsByGrepAsync(
        string workingDirectory, string needle, int limit, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(needle))
            return [];

        var pattern = $"(^|[^A-Za-z0-9]){EscapeForPosixRegex(needle.Trim())}([^0-9]|$)";
        var (code, stdout, stderr) = await RunReadOnlyAsync(
            workingDirectory, ct,
            "log", $"-{Math.Max(1, limit)}", "--extended-regexp", "--regexp-ignore-case",
            $"--grep={pattern}", "--format=%H%x00%h%x00%an%x00%aI%x00%s%x01");
        if (code != 0)
        {
            _logger.LogDebug("git log --grep failed in {Dir}: {Err}", workingDirectory, stderr);
            return null;
        }
        return ParseCommits(stdout);
    }

    /// <summary>
    /// POSIX ERE metacharacters, escaped. A card identifier contains none of them today; this is
    /// here so that stays true of whatever else is ever grepped for.
    /// </summary>
    private static string EscapeForPosixRegex(string literal)
    {
        var escaped = new StringBuilder(literal.Length + 8);
        foreach (var c in literal)
        {
            if (@".[]\()*+?{}|^$".Contains(c))
                escaped.Append('\\');
            escaped.Append(c);
        }
        return escaped.ToString();
    }

    /// <summary>
    /// Commit subjects, newest first, as <c>git log --oneline</c> writes them. Null — never an
    /// empty list — when git could not answer at all, so a caller can tell "nothing committed yet"
    /// apart from "the question could not be asked".
    ///
    /// <para><paramref name="from"/> null logs <paramref name="to"/>'s own history; otherwise the
    /// range <c>from..to</c>, which is the "what has this branch added" reading. <paramref
    /// name="since"/> bounds it by committer date for the branch-less case (a Shared task commits
    /// straight onto HEAD, so its dispatch time is the only boundary there is).</para>
    ///
    /// <para>Read-only by construction — see <see cref="RunReadOnlyAsync"/>.</para>
    /// </summary>
    public async Task<IReadOnlyList<string>?> LogOnelineAsync(
        string workingDirectory, string? from, string to, int limit, DateTime? since, CancellationToken ct)
    {
        var args = new List<string> { "log", "--oneline", "--no-decorate", $"-{Math.Max(1, limit)}" };
        if (since is { } cutoff)
            args.Add($"--since={cutoff:yyyy-MM-ddTHH:mm:ssZ}");
        args.Add(string.IsNullOrWhiteSpace(from) ? to : $"{from}..{to}");

        var (code, stdout, stderr) = await RunReadOnlyAsync(workingDirectory, ct, [.. args]);
        if (code != 0)
        {
            _logger.LogDebug("git log failed in {Dir}: {Err}", workingDirectory, stderr);
            return null;
        }
        return stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// Commits on <c><paramref name="from"/>..<paramref name="to"/></c>, null when git could not answer. One git
    /// child: for a caller that does not use the changed-file count of <see cref="CountRangeAsync"/>. Read-only.
    /// </summary>
    public async Task<int?> CountCommitsAsync(string workingDirectory, string from, string to, CancellationToken ct)
    {
        var (commitCode, commitOut, commitErr) = await RunReadOnlyAsync(
            workingDirectory, ct, "rev-list", "--count", $"{from}..{to}");
        if (commitCode == 0 && int.TryParse(commitOut.Trim(), out var n))
            return n;
        _logger.LogDebug("git rev-list --count failed in {Dir}: {Err}", workingDirectory, commitErr);
        return null;
    }

    /// <summary>
    /// Commits and changed-file counts on <c><paramref name="from"/>..<paramref name="to"/></c>
    /// (CARD-0159 S3). Null either counter when that git command could not answer, so a caller can
    /// tell "zero commits" apart from "the question could not be asked". Read-only.
    /// </summary>
    public async Task<(int? Commits, int? Files)> CountRangeAsync(
        string workingDirectory, string from, string to, CancellationToken ct)
    {
        var range = $"{from}..{to}";
        var commits = await CountCommitsAsync(workingDirectory, from, to, ct);

        var (fileCode, fileOut, fileErr) = await RunReadOnlyAsync(
            workingDirectory, ct, "diff", "--name-only", range);
        int? files = null;
        if (fileCode == 0)
        {
            files = fileOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Length;
        }
        else
        {
            _logger.LogDebug("git diff --name-only failed in {Dir}: {Err}", workingDirectory, fileErr);
        }

        return (commits, files);
    }

    /// <summary>How much uncommitted work is sitting in a workspace. Null when git could not answer.</summary>
    public sealed record WorkingTreeCounts(int Changed, int Untracked);

    /// <summary>
    /// <c>git status --porcelain</c> reduced to two counts — the "has it written anything" signal,
    /// without dragging every path into a model prompt.
    ///
    /// <para>Deliberately its own method rather than a reuse of <see cref="GetChangesAsync"/>: this
    /// one goes through <see cref="RunReadOnlyAsync"/>, and that flag is the whole reason a probe
    /// built on it can honestly call itself read-only.</para>
    /// </summary>
    public async Task<WorkingTreeCounts?> GetWorkingTreeCountsAsync(
        string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunReadOnlyAsync(
            workingDirectory, ct, "status", "--porcelain", "-z", "--untracked-files=all");
        if (code != 0)
        {
            _logger.LogDebug("git status failed in {Dir}: {Err}", workingDirectory, stderr);
            return null;
        }

        var changed = 0;
        var untracked = 0;
        var records = stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            if (record.Length < 4)
                continue;
            if (record[0] == '?' || record[1] == '?') untracked++;
            else changed++;
            // A rename/copy emits its ORIGINAL path as the next record; counting it would
            // double-count one file.
            if (record[0] is 'R' or 'C')
                i++;
        }
        return new WorkingTreeCounts(changed, untracked);
    }

    /// <summary>
    /// Dirty paths among an explicit, repo-relative path set. This is deliberately a scoped
    /// <c>git status --porcelain</c> rather than a diff: callers can learn whether reported work
    /// landed without reading its contents or inferring who made it.
    /// </summary>
    /// <returns>Null when git could not answer; otherwise the dirty or untracked paths only.</returns>
    public async Task<IReadOnlyList<string>?> GetDirtyPathsAsync(
        string workingDirectory, IReadOnlyList<string> relativePaths, CancellationToken ct)
    {
        if (relativePaths.Count == 0)
            return [];

        var args = new List<string> { "status", "--porcelain", "-z", "--untracked-files=all", "--" };
        args.AddRange(relativePaths);
        var (code, stdout, stderr) = await RunReadOnlyAsync(workingDirectory, ct, [.. args]);
        if (code != 0)
        {
            _logger.LogDebug("scoped git status failed in {Dir}: {Err}", workingDirectory, stderr);
            return null;
        }

        var dirty = new List<string>();
        var records = stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            if (record.Length < 4)
                continue;

            dirty.Add(record[3..].Replace('\\', '/'));
            // A rename/copy emits its original path as the next record. It is still one dirty
            // reported path, so skip that extra porcelain record.
            if (record[0] is 'R' or 'C')
                i++;
        }

        return dirty.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// A git read that takes NO optional locks. A bare <c>git status</c> refreshes — and therefore
    /// WRITES — the index; <c>--no-optional-locks</c> is what turns the call into an honest read,
    /// which matters when the caller has promised not to touch the workspace it is inspecting
    /// (CARD-0047 §1.6). It is a git-level option, so it goes BEFORE the subcommand.
    /// </summary>
    internal Task<(int Code, string Stdout, string Stderr)> RunReadOnlyAsync(
        string workingDirectory, CancellationToken ct, params string[] args) =>
        RunAsync(workingDirectory, ct, ["--no-optional-locks", .. args]);

    /// <summary>
    /// Every file git knows about or would add (tracked + untracked-but-not-ignored), workspace
    /// relative. The "show all files" listing — .gitignore keeps node_modules/bin out for free.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListFilesAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(
            workingDirectory, ct, "ls-files", "-z", "--cached", "--others", "--exclude-standard");
        if (code != 0)
            return [];
        return stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Which workspace-relative paths would disappear from <see cref="ListFilesAsync"/> if
    /// <paramref name="pattern"/> were added to .gitignore.
    ///
    /// Git does the matching, not us: the pattern goes into a temporary excludes file that is fed
    /// in via <c>-c core.excludesFile=</c>, and the listing is re-run. Whatever vanished is what
    /// the pattern catches. Reimplementing gitignore glob semantics (negation, anchoring,
    /// directory-only, precedence) would give a preview that disagrees with reality, which is
    /// worse than no preview.
    ///
    /// TRACKED files never disappear — gitignore does not apply to them — so an attempt to ignore
    /// something already committed truthfully previews as "nothing", which is exactly what adding
    /// the line would achieve.
    /// </summary>
    public async Task<IgnoreMatchSets> PreviewIgnoreAsync(
        string workingDirectory, string pattern, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return IgnoreMatchSets.Empty;

        var tempExcludes = Path.Combine(
            Path.GetTempPath(), $"antiphon-ignore-preview-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(tempExcludes, pattern.Trim() + "\n", ct);

            // Untracked: what leaves the listing the file view is built from.
            var listedBefore = await ListFilesAsync(workingDirectory, ct);
            var listedAfter = await ReadPathsAsync(
                workingDirectory, ct,
                "-c", $"core.excludesFile={tempExcludes}",
                "ls-files", "-z", "--cached", "--others", "--exclude-standard");
            var stillListed = listedAfter.ToHashSet(StringComparer.Ordinal);
            var disappears = listedBefore.Where(p => !stillListed.Contains(p)).ToList();

            // Tracked: files the pattern covers that git will keep tracking anyway. Diffed against
            // the baseline so only the NEW pattern's effect shows.
            var trackedBefore = (await ReadPathsAsync(
                workingDirectory, ct, "ls-files", "-z", "--cached", "--ignored", "--exclude-standard"))
                .ToHashSet(StringComparer.Ordinal);
            var trackedAfter = await ReadPathsAsync(
                workingDirectory, ct,
                "-c", $"core.excludesFile={tempExcludes}",
                "ls-files", "-z", "--cached", "--ignored", "--exclude-standard");
            var trackedMatches = trackedAfter.Where(p => !trackedBefore.Contains(p)).ToList();

            return new IgnoreMatchSets(disappears, trackedMatches);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Ignore preview failed in {Root}", workingDirectory);
            return IgnoreMatchSets.Empty;
        }
        finally
        {
            try { File.Delete(tempExcludes); } catch { /* temp file */ }
        }
    }

    private async Task<IReadOnlyList<string>> ReadPathsAsync(
        string workingDirectory, CancellationToken ct, params string[] args)
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, args);
        return code != 0 ? [] : stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>
    /// Appends a pattern to the workspace's top-level .gitignore, creating the file if needed.
    /// Returns the file written, or null when the directory is not a repository. Idempotent — a
    /// pattern already present is not added twice.
    /// </summary>
    public async Task<string?> AppendIgnoreAsync(
        string workingDirectory, string pattern, CancellationToken ct)
    {
        var trimmed = pattern.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return null;

        // The .gitignore belongs at the toplevel of THIS checkout — for a linked worktree that is
        // the worktree's own root, not the primary repo's.
        var (code, stdout, _) = await RunAsync(
            workingDirectory, ct, "rev-parse", "--path-format=absolute", "--show-toplevel");
        if (code != 0)
            return null;

        var toplevel = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(toplevel))
            return null;

        var gitignore = Path.Combine(Path.GetFullPath(toplevel), ".gitignore");
        var existing = File.Exists(gitignore) ? await File.ReadAllTextAsync(gitignore, ct) : string.Empty;

        var alreadyPresent = existing
            .Split('\n')
            .Select(l => l.Trim())
            .Any(l => string.Equals(l, trimmed, StringComparison.Ordinal));
        if (alreadyPresent)
            return gitignore;

        var needsNewline = existing.Length > 0 && !existing.EndsWith('\n');
        await File.AppendAllTextAsync(gitignore, (needsNewline ? "\n" : "") + trimmed + "\n", ct);
        _logger.LogInformation("Added ignore pattern {Pattern} to {GitIgnore}", trimmed, gitignore);
        return gitignore;
    }

    /// <summary>
    /// Which repo the directory belongs to and what is checked out there. RepoRoot is the MAIN
    /// checkout's root: a linked worktree's --git-common-dir lives under the primary repo, so
    /// resolving its parent maps any worktree (or subdirectory) back to the repo it came from.
    /// Non-repos degrade to IsGitRepository=false, never an error.
    /// </summary>
    public Task<WorkspaceGitInfoDto> GetWorkspaceInfoAsync(string workingDirectory, CancellationToken ct) =>
        GetWorkspaceInfoAsync(workingDirectory, refresh: false, ct);

    internal async Task<WorkspaceGitInfoDto> GetWorkspaceInfoAsync(string workingDirectory, bool refresh, CancellationToken ct)
    {
        var (code, stdout, _) = await ProbeRepositoryAsync(workingDirectory, refresh, ct,
            "rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir");
        string[] lines = code == 0
            ? stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];
        if (lines.Length < 2)
            return new WorkspaceGitInfoDto(workingDirectory, false, null, null, false);

        var toplevel = Path.GetFullPath(lines[0]);
        var commonDir = Path.GetFullPath(lines[1]);

        // Bare/odd layouts (common dir not named ".git") fall back to the local toplevel.
        var repoRoot = string.Equals(Path.GetFileName(commonDir), ".git", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(commonDir) ?? toplevel
            : toplevel;
        var isWorktree = !string.Equals(toplevel, repoRoot, StringComparison.OrdinalIgnoreCase);

        // `branch --show-current` is empty on detached HEAD and survives an unborn branch,
        // unlike `rev-parse --abbrev-ref HEAD` which hard-fails before the first commit.
        var (branchCode, branchOut, _) = await RunAsync(workingDirectory, ct, "branch", "--show-current");
        var branch = branchCode == 0 ? branchOut.Trim() : "";

        return new WorkspaceGitInfoDto(
            workingDirectory, true, repoRoot, branch.Length > 0 ? branch : null, isWorktree);
    }

    /// <summary>All worktrees of the repo containing the directory — main checkout first.</summary>
    public async Task<IReadOnlyList<WorktreeEntryDto>> ListWorktreesAsync(
        string workingDirectory, CancellationToken ct)
    {
        IReadOnlyList<GitWorktree> worktrees;
        try { worktrees = await Open(workingDirectory).WorktreesAsync(ct); }
        catch (GitCommandException ex)
        {
            _logger.LogDebug("git worktree list failed in {Dir}: {Err}", workingDirectory, ex.Result.Diagnostic);
            return [];
        }
        return ToWorktreeEntries(worktrees);
    }

    /// <summary>The main checkout is the first listed; a bare main repo is skipped — it has no browsable tree.</summary>
    internal static IReadOnlyList<WorktreeEntryDto> ToWorktreeEntries(IReadOnlyList<GitWorktree> worktrees)
    {
        const string heads = "refs/heads/";
        return worktrees
            .Select((worktree, index) => (worktree, index))
            .Where(item => !item.worktree.IsBare)
            .Select(item => new WorktreeEntryDto(
                Path.GetFullPath(item.worktree.Path),
                item.worktree.Branch is { } branch && branch.StartsWith(heads, StringComparison.Ordinal)
                    ? branch[heads.Length..]
                    : item.worktree.Branch,
                IsMain: item.index == 0, item.worktree.IsLocked, item.worktree.IsDetached))
            .ToArray();
    }

    /// <summary>
    /// Parses `git worktree list --porcelain`: blocks of `worktree &lt;path&gt;` / `HEAD` /
    /// `branch refs/heads/x`|`detached` / `locked` / `bare`, blank-line separated. The first
    /// block is the main checkout; a bare main repo is skipped — it has no browsable tree.
    /// </summary>
    internal static IReadOnlyList<WorktreeEntryDto> ParseWorktreeList(string porcelain)
    {
        var entries = new List<WorktreeEntryDto>();
        string? path = null;
        string? branch = null;
        bool detached = false, locked = false, bare = false;
        var blockIndex = 0;

        void Flush()
        {
            if (path is not null && !bare)
                entries.Add(new WorktreeEntryDto(
                    Path.GetFullPath(path), branch, IsMain: blockIndex == 0, locked, detached));
            if (path is not null)
                blockIndex++;
            path = branch = null;
            detached = locked = bare = false;
        }

        foreach (var raw in porcelain.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("worktree ", StringComparison.Ordinal))
            {
                Flush();
                path = line["worktree ".Length..];
            }
            else if (line.StartsWith("branch ", StringComparison.Ordinal))
            {
                branch = line["branch ".Length..];
                const string heads = "refs/heads/";
                if (branch.StartsWith(heads, StringComparison.Ordinal))
                    branch = branch[heads.Length..];
            }
            else if (line == "detached") detached = true;
            else if (line == "bare") bare = true;
            else if (line == "locked" || line.StartsWith("locked ", StringComparison.Ordinal)) locked = true;
        }
        Flush();
        return entries;
    }

    private static GitFileStatus Classify(char index, char work)
    {
        if (index == '?' || work == '?') return GitFileStatus.Untracked;
        if (index == 'A' || work == 'A') return GitFileStatus.Added;
        if (index == 'D' || work == 'D') return GitFileStatus.Deleted;
        if (index == 'R' || work == 'R') return GitFileStatus.Renamed;
        return GitFileStatus.Modified;
    }

    public sealed record GitIgnoreMatch(string Path, string Source, int Line, string Pattern)
    {
        public string Rule => $"{Source}:{Line}:{Pattern}";
    }

    /// <summary>
    /// <c>git check-ignore --no-index -v -z --stdin</c> over <paramref name="paths"/>.
    /// Verbose output includes effective negation rules; only exclusion records are returned.
    /// </summary>
    public async Task<GitStrictList<GitIgnoreMatch>> CheckIgnoredAsync(
        string workingDirectory, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0)
            return new(true, [], 0);

        var stdin = string.Concat(paths.Select(p => p.Replace('\\', '/') + "\0"));
        var (code, stdout, stderr) = await RunWithInputAsync(
            workingDirectory, stdin, ct, "check-ignore", "--no-index", "-v", "-z", "--stdin");
        if (code is not (0 or 1))
        {
            _logger.LogDebug("git check-ignore failed in {Dir}: {Err}", workingDirectory, stderr);
            return new(false, [], code, $"git check-ignore failed ({code}): {stderr}");
        }

        var matches = new List<GitIgnoreMatch>();
        var fields = stdout.Split('\0');
        for (var i = 0; i + 3 < fields.Length; i += 4)
        {
            var source = fields[i].Replace('\\', '/');
            if (source.Length == 0)
                break;
            _ = int.TryParse(fields[i + 1], out var line);
            var pattern = fields[i + 2];
            // Git reports the winning rule even when it re-includes the path. An escaped
            // leading exclamation mark (\!) is a literal exclusion and must remain a match.
            if (pattern.StartsWith('!'))
                continue;
            var path = fields[i + 3].Replace('\\', '/');
            var sourceName = source;
            if (sourceName.Contains('/'))
                sourceName = sourceName.Contains(".gitignore", StringComparison.Ordinal)
                    ? sourceName
                    : System.IO.Path.GetFileName(sourceName);
            matches.Add(new GitIgnoreMatch(path, sourceName, line, pattern));
        }

        return new(true, matches, code);
    }

    public async Task<(int Code, string Stderr)> StageAsync(
        string workingDirectory, IReadOnlyList<string>? pathspec, CancellationToken ct)
    {
        var args = pathspec is null || pathspec.Count == 0
            ? new[] { "add", "-A" }
            : ["add", "-A", "--", .. pathspec.Select(LiteralPath)];
        var (code, _, stderr) = await RunAsync(workingDirectory, ct, args);
        return (code, stderr);
    }

    public async Task<GitStrictList<string>> StagedPathsAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(
            workingDirectory, ct, "diff", "--cached", "--name-only", "--no-renames", "-z");
        if (code != 0)
            return new(false, [], code, $"git staged-path inspection failed ({code}): {stderr}");
        return new(true, stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Replace('\\', '/'))
            .ToArray(), 0);
    }

    /// <summary>One <c>git ls-files -s</c> for the given directories. Paths are forward-slash.</summary>
    public async Task<GitStrictList<string>> ListIndexedPathsAsync(
        string workingDirectory, IReadOnlyList<string> pathspecs, CancellationToken ct)
    {
        var args = new List<string> { "ls-files", "-s", "-z", "--" };
        args.AddRange(pathspecs);
        var (code, stdout, stderr) = await RunAsync(workingDirectory, ct, [.. args]);
        if (code != 0)
            return new(false, [], code, stderr);
        var paths = new List<string>();
        foreach (var entry in stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = entry.IndexOf('\t');
            if (tab < 0 || tab + 1 >= entry.Length) continue;
            paths.Add(entry[(tab + 1)..].Replace('\\', '/'));
        }
        return new(true, paths, 0);
    }

    public Task<(int Code, string Stdout, string Stderr)> CaptureIndexAsync(string repo, CancellationToken ct) =>
        RunAsync(repo, ct, "write-tree");

    public Task<(int Code, string Stdout, string Stderr)> RestoreIndexAsync(string repo, string tree, CancellationToken ct) =>
        RunAsync(repo, ct, "read-tree", tree);

    public async Task<GitStrictList<string>> ChangedIndexPathsAsync(string repo, string tree, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(repo, ct,
            "diff", "--cached", "--name-only", "--no-renames", "-z", tree);
        return new(code == 0, stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries), code, stderr);
    }

    public async Task<(int Code, string Stderr)> UnstageAsync(
        string workingDirectory, IReadOnlyList<string> paths, CancellationToken ct)
    {
        if (paths.Count == 0)
            return (0, "");
        var (code, _, stderr) = await RunAsync(
            workingDirectory, ct, ["reset", "-q", "--", .. paths.Select(LiteralPath)]);
        return (code, stderr);
    }

    public async Task<(int Code, string Stderr)> CommitOnlyAsync(
        string workingDirectory,
        IReadOnlyList<string>? pathspec,
        string message,
        IReadOnlyList<(string Key, string Value)> trailers,
        CancellationToken ct)
    {
        if ((pathspec is null || pathspec.Count == 0) && _preCommit is not null)
            await _preCommit.SweepAsync(workingDirectory, ct);
        var args = new List<string> { "commit" };
        if (pathspec is { Count: > 0 })
            args.Add("--only");
        args.Add("-m");
        args.Add(message);
        foreach (var (key, value) in trailers)
        {
            args.Add("--trailer");
            args.Add($"{key}={value}");
        }

        if (pathspec is { Count: > 0 })
        {
            args.Add("--");
            args.AddRange(pathspec.Select(LiteralPath));
        }

        var (code, _, stderr) = await RunAsync(workingDirectory, ct, [.. args]);
        return (code, stderr);
    }

    private static string LiteralPath(string path) => ":(literal)" + path;

    public Task<(int Code, string Stdout, string Stderr)> ApprovedCommitPathsAsync(
        string repo, string sha, CancellationToken ct) =>
        RunAsync(repo, ct, "log", "-1", "--format=%(trailers:key=antiphon-paths,valueonly,unfold)", sha);

    public async Task<string?> HeadShaAsync(string workingDirectory, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "rev-parse", "HEAD");
        var sha = stdout.Trim();
        return code == 0 && sha.Length > 0 ? sha : null;
    }

    public async Task<IReadOnlyList<string>> DiffTreePathsAsync(
        string workingDirectory, string sha, CancellationToken ct) =>
        (await TryDiffTreePathsAsync(workingDirectory, sha, ct)).Items;

    public async Task<GitStrictList<string>> TryDiffTreePathsAsync(
        string workingDirectory, string sha, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(
            workingDirectory, ct, "diff-tree", "--root", "--no-commit-id", "--name-only", "--no-renames", "-r", "-z", sha);
        if (code != 0)
            return new(false, [], code, "git diff-tree inspection failed: " + stderr);
        return new(true, stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Replace('\\', '/'))
            .ToArray(), 0);
    }

    public async Task<IReadOnlyList<(string Status, string Path)>> DiffTreeNameStatusAsync(
        string workingDirectory, string sha, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(
            workingDirectory, ct, "diff-tree", "--no-commit-id", "--name-status", "-r", "-z", sha);
        if (code != 0)
            return [];
        var records = stdout.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var list = new List<(string, string)>();
        for (var i = 0; i + 1 < records.Length; i += 2)
            list.Add((records[i], records[i + 1].Replace('\\', '/')));
        return list;
    }

    public async Task<string?> RevParseAsync(string workingDirectory, string rev, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "rev-parse", rev);
        var sha = stdout.Trim();
        return code == 0 && sha.Length > 0 ? sha : null;
    }

    public async Task<IReadOnlyList<string>> ListShasBetweenAsync(
        string workingDirectory, string fromInclusive, string toInclusive, CancellationToken ct) =>
        (await TryListShasBetweenAsync(workingDirectory, fromInclusive, toInclusive, ct)).Items;

    public async Task<GitStrictList<string>> TryListShasBetweenAsync(
        string workingDirectory, string fromInclusive, string toInclusive, CancellationToken ct)
    {
        var (code, stdout, stderr) = await RunAsync(
            workingDirectory, ct, "log", "--format=%H", "-z", $"{fromInclusive}..{toInclusive}");
        if (code != 0)
            return new(false, [], code, "git history inspection failed: " + stderr);
        return new(true, stdout.Split('\0', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), 0);
    }

    public async Task<string?> CommitMessageAsync(string workingDirectory, string sha, CancellationToken ct)
    {
        var (code, stdout, _) = await RunAsync(workingDirectory, ct, "log", "-1", "--format=%B", sha);
        return code == 0 ? stdout : null;
    }

    public Task<string?> UpstreamShaAsync(string workingDirectory, CancellationToken ct) =>
        RevParseAsync(workingDirectory, "@{u}", ct);

    public sealed record UpstreamSnapshot(bool Succeeded, string? Ref, string? Sha);

    public async Task<UpstreamSnapshot> InspectUpstreamAsync(string repo, CancellationToken ct)
    {
        var branch = await RunAsync(repo, ct, "symbolic-ref", "--quiet", "HEAD");
        if (branch.Code == 1) return new(true, null, null); // Detached HEAD has no configured upstream.
        if (branch.Code != 0) return new(false, null, null);
        var reference = await RunAsync(repo, ct, "for-each-ref", "--format=%(upstream)", branch.Stdout.Trim());
        if (reference.Code != 0) return new(false, null, null);
        var name = reference.Stdout.Trim();
        if (name.Length == 0) return new(true, null, null);
        var sha = await RevParseAsync(repo, name, ct);
        return new(sha is not null, name, sha);
    }

    /// <summary>Recovery accepts only the exact trailer block for this settlement, never prose mentioning a task.</summary>
    public async Task<GitStrictList<string>> FindSettlementCommitsAsync(
        string repo, Guid taskId, string settlement, CancellationToken ct)
        => await FindGatedCommitsAsync(repo, taskId, "antiphon-settlement", settlement, ct);

    public Task<GitStrictList<string>> FindCommitOperationAsync(
        string repo, Guid taskId, Guid operationId, CancellationToken ct) =>
        FindGatedCommitsAsync(repo, taskId, "antiphon-operation", operationId.ToString("D"), ct);

    // The shared identity resolver for immediate inspection, HTTP recovery and settlement
    // recovery. The checkout is not the attempt identity: refs can move after Git commits
    // but before the receipt is saved. Two legs, never --reflog (CARD-0527: the full reflog
    // walk costs 74-135s in a many-worktree checkout and exceeded the git budget on every
    // settle since go-live). Coverage: every ref, plus every commit this checkout's HEAD has
    // pointed at within reflog retention -- a gated commit is porcelain `git commit` at HEAD,
    // so logs/HEAD records it even after the branch that held it is deleted.
    private async Task<GitStrictList<string>> FindGatedCommitsAsync(
        string repo, Guid taskId, string identityKey, string identity, CancellationToken ct)
    {
        var unbornHead = false;
        var head = await RunAsync(repo, ct, "rev-parse", "--verify", "--quiet", "HEAD");
        if (head.Code != 0)
        {
            // An unborn checkout can still have attempts on other refs or in reflogs.
            // Validate it, then search history; never interpret it as an empty repository.
            var unborn = false;
            if (head.Code == 1)
            {
                var branch = await RunAsync(repo, ct, "symbolic-ref", "--quiet", "HEAD");
                if (branch.Code == 0 && branch.Stdout.Trim().StartsWith("refs/heads/", StringComparison.Ordinal))
                {
                    var exists = await RunAsync(repo, ct, "show-ref", "--verify", "--quiet", branch.Stdout.Trim());
                    unborn = exists.Code == 1;
                }
            }
            if (!unborn) return new(false, [], head.Code, head.Stderr);
            unbornHead = true;
        }
        var refs = await RunAsync(repo, ct, "log", "--all", "--fixed-strings", "--all-match",
            $"--grep={taskId:D}", $"--grep={identity}", "--format=%H");
        if (refs.Code != 0) return new(false, [], refs.Code, refs.Stderr);
        var candidates = SplitShas(refs.Stdout);
        if (!unbornHead)
        {
            // An unborn HEAD has no reflog to walk (`log -g HEAD` exits 128 there); refs alone
            // cover it. Dropped combination: unborn HEAD *and* the commit gone from every ref.
            var reflog = await RunAsync(repo, ct, "log", "--walk-reflogs", "HEAD", "--fixed-strings", "--all-match",
                $"--grep={taskId:D}", $"--grep={identity}", "--format=%H");
            if (reflog.Code != 0) return new(false, [], reflog.Code, reflog.Stderr);
            candidates = candidates.Concat(SplitShas(reflog.Stdout));
        }
        var matches = new List<string>();
        foreach (var sha in candidates.Distinct(StringComparer.Ordinal))
        {
            // The history grep is only a candidate filter, never identity proof.
            var trailers = await ReadTrailersAsync(repo, sha, ct);
            if (!trailers.Succeeded) return new(false, [], trailers.ExitCode, trailers.Error);
            var pairs = trailers.Items;
            if (HasExactTrailer(pairs, "antiphon", "true") && HasExactTrailer(pairs, "antiphon-task", taskId.ToString("D"))
                && HasExactTrailer(pairs, "antiphon-commit", "gated") && HasExactTrailer(pairs, identityKey, identity))
                matches.Add(sha);
        }
        return new(true, matches, 0);
    }

    private static IEnumerable<string> SplitShas(string stdout) =>
        stdout.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    public sealed record GitTrailer(string Key, string Value);

    /// <summary>
    /// Reads one commit's trailer block through Git's own parser, so every configured
    /// <c>trailer.separators</c> spelling yields the same pairs. Body prose is never a trailer.
    /// </summary>
    public async Task<GitStrictList<GitTrailer>> ReadTrailersAsync(string repo, string sha, CancellationToken ct)
    {
        // Let Git recognize its configured separators, then emit unambiguous key/value boundaries.
        var trailers = await RunAsync(repo, ct, "log", "-1",
            "--format=%(trailers:only,unfold,key_value_separator=%x00,separator=%x00)", sha);
        if (trailers.Code != 0) return new(false, [], trailers.Code, trailers.Stderr);
        var fields = trailers.Stdout.TrimEnd('\r', '\n').Split('\0');
        if (fields.Length == 1 && fields[0].Length == 0) return new(true, [], 0);
        if (fields.Length % 2 != 0) return new(false, [], -1, "Malformed parsed Git trailers.");
        return new(true, fields.Chunk(2).Select(p => new GitTrailer(p[0], p[1])).ToArray(), 0);
    }

    /// <summary>Exactly one occurrence of the key (case-insensitive), and its value ordinal-equal.</summary>
    public static bool HasExactTrailer(IReadOnlyList<GitTrailer> trailers, string key, string value)
    {
        var matches = trailers.Where(t => t.Key.Equals(key, StringComparison.OrdinalIgnoreCase)).ToArray();
        return matches.Length == 1 && matches[0].Value == value;
    }

    private bool? _inProcessReads;
    private IReadOnlyDictionary<string, string?>? _childEnvironment;

    /// <summary>Whether this service's git children (the configured executable, the server's environment) read the
    /// repository libgit2 opens; worked out once per instance. Another executable than plain <c>git</c> never is.</summary>
    private bool InProcessReadsEligible()
    {
        if (_inProcessReads is { } known) return known;
        bool eligible;
        try
        {
            var probe = new ProcessStartInfo { FileName = _settings.ExecutableName };
            probe.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            ServerGitProcess.DisableAutoMaintenance(probe);
            eligible = Antiphon.GitInProcess.InProcessGitReads.Enabled
                && Antiphon.GitInProcess.InProcessGitReads.ChildReadsSameRepository(probe);
            // Remote get-url reads config, so it is judged against the child's environment.
            _childEnvironment = new Dictionary<string, string?>(probe.Environment,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        }
        catch (Exception) { eligible = false; }
        _inProcessReads = eligible;
        return eligible;
    }

    private WorkspaceGitRunner? _runner;

    /// <summary>The checkout at <paramref name="path"/>, asked by intent; its git commands run through <see cref="RunAsync"/>.</summary>
    private IGitRepository Open(string path) => new GitCommandRepository(_runner ??= new WorkspaceGitRunner(this), path);

    private sealed class WorkspaceGitRunner(GitWorkspaceService owner) : IGitCommandRunner
    {
        public async Task<LandingGitResult> RunAsync(string repository, IReadOnlyList<string> arguments, CancellationToken ct)
        {
            var (code, stdout, stderr) = await owner.RunAsync(repository, ct, [.. arguments]);
            return new LandingGitResult(code, stdout, stderr);
        }
    }

    protected internal virtual Task<(int Code, string Stdout, string Stderr)> RunAsync(
        string workingDirectory, CancellationToken ct, params string[] args) =>
        RunCoreAsync(workingDirectory, stdin: null, ct, args);

    protected internal virtual Task<(int Code, string Stdout, string Stderr)> RunWithInputAsync(
        string workingDirectory, string input, CancellationToken ct, params string[] args) =>
        RunCoreAsync(workingDirectory, input, ct, args);

    private async Task<(int Code, string Stdout, string Stderr)> RunCoreAsync(
        string workingDirectory, string? stdin, CancellationToken ct, params string[] args)
    {
        ct.ThrowIfCancellationRequested();
        if (workingDirectory.Length != 0 && !Directory.Exists(workingDirectory))
            return (-1, "", "Git working directory is unavailable.");

        using var span = ServerGitProcess.Span("workspace", args);
        // Reads git answers without a word on stderr are answered in process when libgit2's answer is git's own
        // (InProcessGitReads, same rules as the land's runner; ANTIPHON_GIT_INPROCESS=off turns it off).
        if (stdin is null && InProcessReadsEligible() && GitRepositoryProbeCache.MayOpenDirectly(workingDirectory)
            && Antiphon.GitInProcess.InProcessGitReads.TryAnswerSilently(workingDirectory, args, _childEnvironment) is { } answered)
        {
            ct.ThrowIfCancellationRequested();
            span?.SetTag("git.spawned", false);
            return (answered.ExitCode, answered.Output, "");
        }
        Process? process = null;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = _settings.ExecutableName,
                WorkingDirectory = workingDirectory,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = stdin is not null,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            if (stdin is not null)
                psi.StandardInputEncoding = new UTF8Encoding(false);
            foreach (var a in args)
                psi.ArgumentList.Add(a);
            psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
            ServerGitProcess.DisableAutoMaintenance(psi);
            // Discovery caches only Git's explicit negative result.
            if (args is ["rev-parse", "--is-inside-work-tree" or "--show-toplevel"]
                or ["rev-parse", "--path-format=absolute", "--show-toplevel", "--git-common-dir"])
                psi.Environment["LC_ALL"] = "C";

            using var lease = await _gate.EnterAsync(ct);
            process = Process.Start(psi);
            if (process is null)
                return (-1, "", $"{_settings.ExecutableName} failed to start");

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var timeout = TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds));
            timeoutCts.CancelAfter(timeout);
            var stdoutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stderrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            if (stdin is not null)
            {
                await process.StandardInput.WriteAsync(stdin.AsMemory(), timeoutCts.Token);
                process.StandardInput.Close();
            }

            await process.WaitForExitAsync(timeoutCts.Token);
            return (process.ExitCode, await stdoutTask, await stderrTask);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (ct.IsCancellationRequested)
                throw;

            _logger.LogWarning(
                "git {Args} timed out after {Timeout} in {Dir}; child killed",
                string.Join(' ', args), TimeSpan.FromSeconds(Math.Max(1, _settings.TimeoutSeconds)), workingDirectory);
            WaitForExitBounded(process, 2000);
            return (-1, "", "timeout");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "git {Args} failed in {Dir}", string.Join(' ', args), workingDirectory);
            return (-1, "", ex.Message);
        }
        finally
        {
            if (process is not null)
                _cardFiles?.NoteServerGit(workingDirectory, args);
            process?.Dispose();
        }
    }

    private static void TryKill(Process? process)
    {
        if (process is null)
            return;

        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
            // A concurrently-exiting child is already the desired state.
        }
    }

    private static void WaitForExitBounded(Process? process, int milliseconds)
    {
        if (process is null)
            return;
        try
        {
            if (!process.HasExited)
                process.WaitForExit(milliseconds);
        }
        catch (InvalidOperationException)
        {
            // Already disposed or never started.
        }
    }

}

public enum GitFileStatus
{
    None = 0,
    Modified = 1,
    Added = 2,
    Deleted = 3,
    Renamed = 4,
    Untracked = 5,
}

/// <summary>
/// What a candidate .gitignore pattern would catch, split by what git will actually do about it.
/// </summary>
/// <param name="Disappears">Untracked paths that would leave the file listing.</param>
/// <param name="TrackedMatches">
/// Tracked paths the pattern covers. These do NOT disappear — gitignore has no effect on tracked
/// files — so a dialog that lumped them in with the rest would promise something git will not do.
/// </param>
public sealed record IgnoreMatchSets(
    IReadOnlyList<string> Disappears,
    IReadOnlyList<string> TrackedMatches)
{
    public static readonly IgnoreMatchSets Empty = new([], []);
}
