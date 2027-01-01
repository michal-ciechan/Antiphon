using System.Collections.Immutable;
using System.Security.Cryptography;
using Antiphon.Server.Application.Interfaces;
using Antiphon.Server.Application.Services;
using Antiphon.Server.Application.Settings;
using Antiphon.Server.Domain.Entities;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;

namespace Antiphon.Server.Infrastructure.Git;

/// <summary>
/// CARD-1446 D-4 (S4a): copies each evidence-class ignored file to
/// <c>&lt;WorktreeCleanup:RetainedEvidenceRoot&gt;/&lt;taskId:N&gt;/&lt;attemptId:N&gt;/&lt;relative&gt;</c> before guarded
/// removal deletes the tree, hashing the source while copying and the destination after. It is a copy,
/// never a move: the gate's second reading requires the evidence set unchanged. Refusals (a non-null
/// <see cref="WorktreeEvidenceRetentionResult.Reason"/>) keep the tree: <c>evidence_retention_budget_files</c>
/// and <c>evidence_retention_budget_bytes</c> before any copy, <c>evidence_retention_conflict</c> for an existing
/// destination with unrelated bytes, <c>evidence_retention_verify_failed</c> for a copy whose bytes differ,
/// <c>evidence_retention_source_missing</c> for a listed path that is gone. Before any of that,
/// <c>evidence_retention_root_empty</c>, <c>evidence_retention_root_relative</c> and
/// <c>evidence_retention_root_inside_worktree</c> refuse a root that is unusable or inside a managed
/// worktree (CARD-1468). The task owns its attempt directory. Outside writes are unsupported.
/// </summary>
public sealed class FileSystemEvidenceRetention : IWorktreeEvidenceRetention
{
    private readonly WorktreeCleanupSettings _cleanup;
    private readonly GitSettings _git;
    private readonly ILogger<FileSystemEvidenceRetention> _logger;
    private readonly Func<string, CancellationToken, Task<string>>? _destinationDigest;

    /// <param name="destinationDigest">
    /// Replaces only the staged file hash. A mismatch discards the staged file before publication.
    /// </param>
    public FileSystemEvidenceRetention(IOptions<WorktreeCleanupSettings> cleanup, IOptions<GitSettings> git,
        ILogger<FileSystemEvidenceRetention> logger,
        Func<string, CancellationToken, Task<string>>? destinationDigest = null)
    {
        _cleanup = cleanup.Value;
        _git = git.Value;
        _logger = logger;
        _destinationDigest = destinationDigest;
    }

    public string Root => ResolveRoot(WorktreeRoots.ResolveOrEmpty(_git));

    private string ResolveRoot(string managed)
    {
        if (!string.IsNullOrWhiteSpace(_cleanup.RetainedEvidenceRoot)) return _cleanup.RetainedEvidenceRoot;
        return managed.Length == 0 ? "" : Path.Combine(managed, ".retained");
    }

    public async Task<WorktreeEvidenceRetentionResult> RetainAsync(AgentTask task, string worktreePath,
        ImmutableArray<string> relativePaths, Guid? attemptId, CancellationToken ct)
    {
        if (relativePaths.IsDefaultOrEmpty) return WorktreeEvidenceRetentionResult.Nothing;
        var rootProblem = RetainedRootProblem(worktreePath, out var root);
        if (rootProblem is not null) return Refuse(rootProblem);
        if (relativePaths.Length > _cleanup.MaxRetainedEvidenceFiles) return Refuse("evidence_retention_budget_files");

        // Budget first, so a refusal copies nothing; the classifier already rejected rooted or escaping paths.
        var sources = new List<(string Relative, FileInfo Info)>(relativePaths.Length);
        long total = 0;
        foreach (var relative in relativePaths)
        {
            var normalized = WorktreeIgnoredContentClassifier.Normalize(relative);
            if (WorktreeIgnoredContentClassifier.IsRootedOrEscaping(normalized)) return Refuse("evidence_retention_path_escapes");
            var info = new FileInfo(Path.Combine(worktreePath, normalized.Replace('/', Path.DirectorySeparatorChar)));
            if (!info.Exists) return Refuse("evidence_retention_source_missing");
            total += info.Length;
            if (total > _cleanup.MaxRetainedEvidenceBytes) return Refuse("evidence_retention_budget_bytes");
            sources.Add((normalized, info));
        }

        var destinationRoot = Path.Combine(root, task.Id.ToString("N"), (attemptId ?? Guid.Empty).ToString("N"));
        var files = ImmutableArray.CreateBuilder<RetainedWorktreeFile>(sources.Count);
        foreach (var (relative, info) in sources)
        {
            ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(destinationRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            var directory = Path.GetDirectoryName(destination)!;
            Directory.CreateDirectory(directory);
            var existing = new FileInfo(destination);
            string sourceHash;
            if (existing.Exists && existing.Length == info.Length)
            {
                sourceHash = await HashAsync(info.FullName, ct);
                if (!string.Equals(await HashAsync(destination, ct), sourceHash, StringComparison.Ordinal))
                    return Refuse("evidence_retention_conflict");
            }
            else
            {
                // Legacy copies wrote directly to this task/attempt/path. Only a nonempty,
                // byte-for-byte prefix can be attributed to an interrupted copy.
                if (existing.Exists && (existing.Length == 0 || existing.Length > info.Length
                    || !await MatchesPrefixAsync(info.FullName, destination, ct)))
                    return Refuse("evidence_retention_conflict");

                var staged = Path.Combine(directory, $".retain-{Guid.NewGuid():N}.tmp");
                var output = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous);
                try
                {
                    await using (output)
                        sourceHash = await CopyHashingAsync(info.FullName, output, ct);
                    var stagedHash = await (_destinationDigest ?? HashAsync)(staged, ct);
                    if (stagedHash != sourceHash)
                        return Refuse("evidence_retention_verify_failed");
                    File.Move(staged, destination, overwrite: existing.Exists);
                }
                finally { TryDelete(staged); }
            }
            files.Add(new RetainedWorktreeFile(relative, destination, info.Length, sourceHash));
        }

        _logger.LogInformation("Worktree evidence retained task={TaskId} attempt={AttemptId} files={Files} bytes={Bytes} root={Root}",
            task.Id, attemptId, files.Count, total, destinationRoot);
        return new WorktreeEvidenceRetentionResult(destinationRoot, files.ToImmutable(), null);
    }

    private string? RetainedRootProblem(string worktreePath, out string root)
    {
        var managed = WorktreeRoots.ResolveOrEmpty(_git);
        root = ResolveRoot(managed);
        if (root.Length == 0) return "evidence_retention_root_empty";
        if (!Path.IsPathFullyQualified(root))
            return "evidence_retention_root_relative";

        root = Path.GetFullPath(root);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (IsContained(Path.GetRelativePath(worktreePath, root)))
            return "evidence_retention_root_inside_worktree";
        if (managed.Length == 0) return null;
        var relative = Path.GetRelativePath(managed, root);
        if (IsContained(relative) && relative != ".")
        {
            var leaf = relative.Split(Path.DirectorySeparatorChar, 2)[0];
            if (leaf.StartsWith(WorktreeManager.DirectoryPrefix, comparison) || leaf.StartsWith("ws-", comparison)
                || Path.Exists(Path.Combine(managed, leaf, ".git")))
                return "evidence_retention_root_inside_worktree";
        }
        return null;

        // GetRelativePath uses the host's case rules and returns an absolute path across drives.
        static bool IsContained(string relative) => !Path.IsPathRooted(relative)
            && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    private static async Task<bool> MatchesPrefixAsync(string source, string destination, CancellationToken ct)
    {
        await using var input = File.OpenRead(source);
        await using var prior = File.OpenRead(destination);
        var expected = new byte[81920];
        var actual = new byte[81920];
        int read;
        while ((read = await prior.ReadAsync(actual, ct)) > 0)
        {
            await input.ReadExactlyAsync(expected.AsMemory(0, read), ct);
            if (!actual.AsSpan(0, read).SequenceEqual(expected.AsSpan(0, read))) return false;
        }
        return true;
    }

    private static WorktreeEvidenceRetentionResult Refuse(string reason) => new(null, [], reason);

    private static async Task<string> CopyHashingAsync(string source, Stream output, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, ct)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), ct);
        }
        await output.FlushAsync(ct);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
