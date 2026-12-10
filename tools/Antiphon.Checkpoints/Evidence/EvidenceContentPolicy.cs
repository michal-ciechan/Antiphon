using System.Globalization;
using System.Text;
using Antiphon.HostCleanup.Checkpoints;

namespace Antiphon.Checkpoints;

/// <summary>Receipt pack limits, shared by checkpoint publication and explicit validation.</summary>
internal static class EvidenceContentPolicy
{
    internal const string FileLimitVariable = "ANTIPHON_EVIDENCE_MAX_FILE_MIB";
    internal const string PackLimitVariable = "ANTIPHON_EVIDENCE_MAX_PACK_MIB";
    private const long MiB = 1L << 20;

    private static readonly HashSet<string> ForbiddenNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "obj", "node_modules", ".playwright", ".git", "candidate", "source", "dotnet-final",
        "src", "checkout", "worktree", "secrets", "credentials", ".env", "auth.json",
    };

    // CARD-2191: a scheduled run keeps each build's log at builds/<bin-id>/build.log. That folder is named after the
    // isolated output, so it is the one bin* folder admitted, and only that single regular file (under the file cap).
    internal const string BuildLogFolder = "builds";
    internal const string BuildLogName = "build.log";

    private static bool IsBuildLogFolder(string relative, string name) =>
        CheckpointOutputNames.IsIsolatedOutputId(name)
        && string.Equals(Path.GetDirectoryName(relative), BuildLogFolder, StringComparison.Ordinal);

    private static readonly HashSet<string> EvidenceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".json", ".jsonl", ".ndjson", ".trx", ".log", ".md", ".txt", ".yaml", ".yml",
    };

    internal static long FileLimit(Func<string, string?> environment) => Limit(environment(FileLimitVariable), 25);
    internal static long PackLimit(Func<string, string?> environment) => Limit(environment(PackLimitVariable), 256);

    private static long Limit(string? raw, int fallback)
    {
        if (raw is null)
            return fallback * MiB;
        if (int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var mib) && mib > 0)
            return mib * MiB;
        throw new IOException("evidence_limit_invalid");
    }

    internal static void RequireFileSize(ICheckpointCleanupIo io, string path, long maxBytes)
    {
        if (io.Length(path) > maxBytes)
            throw new IOException("evidence_file_too_large: " + Path.GetFileName(path));
    }

    internal sealed class ReceiptSizeRefusal(string message) : IOException(message);

    internal static void RequireReceiptPair(string markdown, string json)
    {
        var max = FileLimit(Environment.GetEnvironmentVariable);
        var markdownBytes = Encoding.UTF8.GetByteCount(markdown);
        var jsonBytes = Encoding.UTF8.GetByteCount(json);
        if (markdownBytes > max)
            throw new ReceiptSizeRefusal("evidence_file_too_large: report.md");
        if (jsonBytes > max)
            throw new ReceiptSizeRefusal("evidence_file_too_large: report.json");
        if ((long)markdownBytes + jsonBytes > PackLimit(Environment.GetEnvironmentVariable))
            throw new ReceiptSizeRefusal("evidence_budget_exceeded: report.md + report.json");
    }

    internal static void RequirePack(string root, ICheckpointCleanupIo io, Func<string, string?> environment,
        CancellationToken cancellationToken, string? executorImage = null)
    {
        var maxFile = FileLimit(environment);
        var maxPack = PackLimit(environment);
        if (io.Stat(root, portable: true).Kind == "symlink")
            throw new IOException("evidence_link: " + Path.GetFileName(root));

        var pending = new Stack<(string Path, bool BuildLog)>();
        pending.Push((root, false));
        long bytes = 0;
        var scanned = 0;
        while (pending.TryPop(out var next))
        {
            var (parent, buildLog) = next;
            foreach (var entry in io.ListAnchored(parent))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (++scanned > 100_000)
                    throw new IOException("evidence_budget_exceeded: entries");
                var path = Path.Combine(parent, entry.Name);
                var relative = Path.GetRelativePath(root, path);
                if (executorImage is not null && path == executorImage && entry.Kind == "directory")
                    continue;
                if (entry.Kind == "symlink")
                    throw new IOException("evidence_link: " + relative);
                if (buildLog && !(entry.Kind == "file" && string.Equals(entry.Name, BuildLogName, StringComparison.Ordinal)))
                    throw new IOException("evidence_forbidden_path: " + relative);
                if (entry.Kind == "directory" && IsBuildLogFolder(relative, entry.Name))
                {
                    pending.Push((path, true));
                    continue;
                }
                if (ForbiddenNames.Contains(entry.Name)
                    || entry.Kind == "directory" && entry.Name.StartsWith("bin", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("evidence_forbidden_path: " + relative);
                if (entry.Kind == "directory")
                {
                    pending.Push((path, false));
                    continue;
                }
                // The run keeps its own zero-byte gates at the pack root. A nonempty gate, or any other name, is still evidence_file_type.
                if (entry.Kind == "file" && entry.Size == 0
                    && relative is ".terminal-publication.lock" or ".cleanup.lock")
                    continue;
                if (entry.Kind != "file" || !EvidenceExtensions.Contains(Path.GetExtension(entry.Name))
                    && !entry.Name.EndsWith("-report.html", StringComparison.OrdinalIgnoreCase))
                    throw new IOException("evidence_file_type: " + relative);
                var size = entry.Size;
                if (size > maxFile)
                    throw new IOException("evidence_file_too_large: " + relative);
                bytes += size;
                if (bytes > maxPack)
                    throw new IOException("evidence_budget_exceeded: " + relative);
            }
        }
    }
}
