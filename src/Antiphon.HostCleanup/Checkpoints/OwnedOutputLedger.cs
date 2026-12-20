using Antiphon.HostCleanup.Checkpoints;
using System.Globalization;
using System.Text.Json;

namespace Antiphon.Checkpoints;

public static class OwnedOutputLedger
{
    public static string? Seal(string root, DateTimeOffset? buildExited = null, bool recordContents = false) =>
        new CheckpointOutputLedger(CheckpointCleanupDefaults.Context).Seal(root, buildExited, recordContents);
    public static int Adopt(string root, DateTimeOffset? hostExited) =>
        new CheckpointOutputLedger(CheckpointCleanupDefaults.Context).Adopt(root, hostExited);
    public static string? Check(string root) =>
        new CheckpointOutputLedger(CheckpointCleanupDefaults.Context).Check(root);
    public static string? CheckForReceipt(string root) =>
        new CheckpointOutputLedger(CheckpointCleanupDefaults.Context).CheckForReceipt(root);
    public static bool HasSeal(string root) => File.Exists(Path.Combine(root, CheckpointOutputLedger.Ledger));
    public static string? Remove(string root, bool dryRun = false) =>
        new CheckpointOutputLedger(CheckpointCleanupDefaults.Context).Remove(root, dryRun);
}

public sealed class CheckpointOutputLedger(CheckpointCleanupContext context)
{
    private ICheckpointCleanupIo Io => context.Io;
    private CheckpointWrite SafeWrite => new(context);
    internal const string Ledger = ".checkpoint-output-ledger.json";
    public string? Seal(string root, DateTimeOffset? buildExited = null, bool recordContents = false)
    {
        try
        {
            if (!Io.FileExists(Path.Combine(root, ".checkpoint-output-owner.json"))) return "output-owner-missing";
            var entries = Inventory(root);
            // CARD-1242: adopt only entries inside the custody window of this process's fresh root
            // and the driver-observed build exit, with size and hash taken now (OutputCustody holds
            // the threat model). Later additions, changes and links still refuse; a root this
            // process did not create, or a seal without an observed exit, adopts nothing.
            var window = SafeWrite.WasCreated(root) ? OutputCustody.For(context, root, buildExited) : null;
            foreach (var relative in entries.Keys)
            {
                var full = Path.Combine(root, relative);
                if (window is not null && SafeWrite.CreationRecord(full) is null)
                    SafeWrite.AdoptCreated(full, window);
                if (!recordContents) continue;
                entries[relative] = SafeWrite.CreationRecord(full) ?? "";
            }
            return SafeWrite.Text(Path.Combine(root, Ledger), JsonSerializer.Serialize(entries), SafeWrite.Under(root));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return "output-inventory-failed"; }
    }

    // A complete receipt seal carries the build-time content records for a later
    // --no-build process. Replay can verify them but does not gain delete authority.
    public string? CheckForReceipt(string root) => CheckForReceipt(root, collectDigests: false, out _);

    // Only a producer may carry its matched creation records forward. A refused receipt,
    // a disk-only replay and files added by a test host contribute no baselines.
    internal string? CheckForReceipt(string root, bool collectDigests,
        out IReadOnlyList<(string Path, long Length, string Sha256)> verified)
    {
        verified = [];
        var ledgerPath = Path.Combine(root, Ledger);
        try
        {
            if (SafeWrite.Preflight(root, [root]) is { } preflight) return Unverified(root, preflight);
            if (!Io.FileExists(ledgerPath)) return Unverified(ledgerPath, "output-ledger-missing");
            var created = SafeWrite.WasCreated(root);
            if (created && (!SafeWrite.MatchesIdentity(root) || !SafeWrite.MatchesCreation(ledgerPath)))
                return Unverified(ledgerPath, "output-ledger-mismatch");
            var expected = JsonSerializer.Deserialize<Dictionary<string, string>>(ReceiptFile.ReadText(context, ledgerPath));
            if (expected is null || expected.Count == 0) return Unverified(ledgerPath, "output-ledger-incomplete");
            var actual = Inventory(root);
            var matched = collectDigests && created ? new List<(string, long, string)>() : null;
            foreach (var (relative, record) in expected)
            {
                if (!actual.ContainsKey(relative))
                    return Unverified(root, "missing sealed entry " + relative);
                var full = Path.Combine(root, relative);
                if (string.IsNullOrEmpty(record)) return Unverified(full, "entry-skipped");
                var memory = SafeWrite.CreationRecord(full);
                if (memory is not null)
                {
                    if (record != memory || !SafeWrite.MatchesCreation(full))
                        return Unverified(full, "output-ledger-mismatch");
                    if (matched is not null && TryFileDigest(memory, out var length, out var sha256))
                        matched.Add((Path.GetFullPath(full), length, sha256));
                }
                else if (record != SafeWrite.Describe(full))
                    return Unverified(full, "output-ledger-mismatch");
            }
            foreach (var relative in actual.Keys.Except(expected.Keys, StringComparer.Ordinal))
            {
                var full = Path.Combine(root, relative);
                if (!SafeWrite.MatchesCreation(full))
                    return Unverified(full, "entry-skipped");
            }
            if (matched is not null) verified = matched;
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return Unverified(root, ex.Message); }
    }

    // CheckpointWrite.Describe records either "directory" or length:SHA256.
    private static bool TryFileDigest(string record, out long length, out string sha256)
    {
        length = 0;
        sha256 = "";
        var separator = record.IndexOf(':');
        if (separator <= 0 || record.Length - separator - 1 != 64 ||
            !long.TryParse(record.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out length))
            return false;
        sha256 = record[(separator + 1)..];
        return sha256.All(char.IsAsciiHexDigit);
    }

    private string Unverified(string path, string reason)
    {
        if (OutputCustody.Stat(context, path) is { IsRegular: true, Links: > 1 })
            reason = "multiple-links";
        return "output_custody_unverified: " + path + " reason=" + reason;
    }

    // CARD-1368: adopt new host-written entries only inside the fresh root's custody window.
    // Existing records win; no observed exit, a foreign root or a linked tree grants no authority.
    // The disk ledger remains the diagnostic build-time inventory.
    public int Adopt(string root, DateTimeOffset? hostExited)
    {
        try
        {
            if (!Io.DirectoryExists(root) || !Io.FileExists(Path.Combine(root, Ledger))) return 0;
            var window = SafeWrite.WasCreated(root) ? OutputCustody.For(context, root, hostExited) : null;
            if (window is null) return 0;
            var adopted = 0;
            foreach (var relative in Inventory(root).Keys)
            {
                var full = Path.Combine(root, relative);
                if (SafeWrite.CreationRecord(full) is not null) continue;
                SafeWrite.AdoptCreated(full, window);
                if (SafeWrite.CreationRecord(full) is not null) adopted++;
            }
            return adopted;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    public string? Check(string root) => Remove(root, dryRun: true);

    public string? Remove(string root, bool dryRun = false) =>
        Remove(root, dryRun, rootAdmitted: false, beforeDelete: null);

    // CheckpointDelete.Evaluate admits the whole tree, including tracked descendants.
    // Direct ledger callers still need their own root preflight.
    internal string? Remove(string root, bool dryRun, bool rootAdmitted, Action? beforeDelete)
    {
        Dictionary<string, string> entries;
        try
        {
            if (!rootAdmitted && SafeWrite.Preflight(root, [root]) is { } preflight) return preflight;
            if (!Io.FileExists(Path.Combine(root, Ledger))) return "output-ledger-missing";
            if (!SafeWrite.WasCreated(root)) return "output-memory-authority-missing; left in place: " + root + "; remove it manually";
            if (!SafeWrite.MatchesIdentity(root)) return "output-identity-mismatch; left in place: " + root;
            // The outer index cannot describe a nested checkout. Scheduled deletes
            // already checked for Git metadata in CheckpointDelete.TreeReason.
            entries = Inventory(root, rejectNestedRepository: !rootAdmitted);
            entries.Add(Ledger, "file");
            foreach (var path in entries.Keys)
                if (!SafeWrite.MatchesCreation(Path.Combine(root, path)))
                    return "output-ledger-mismatch; left in place: " + Path.Combine(root, path);
        }
        catch (NestedRepositoryException) { return "nested_repository"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return "output-inventory-failed"; }

        beforeDelete?.Invoke();
        if (dryRun) return null;
        // Delete only the inventory just verified. Files go first, then directories
        // deepest first. A late addition keeps its directory alive.
        foreach (var (relative, kind) in entries.OrderBy(entry => entry.Value == "directory")
                     .ThenByDescending(entry => entry.Key.Count(c => c == '/')))
        {
            var stopped = DeleteRecorded(Path.Combine(root, relative), directory: kind == "directory");
            if (stopped is not null) return stopped;
        }
        return DeleteRecorded(root, directory: true);
    }

    private string? DeleteRecorded(string full, bool directory)
    {
        if (context.Registry.Identity(full) is not { } expected)
            return "left in place: " + full;
        try
        {
            Io.DeleteAnchored(full, expected, directory);
        }
        catch (IOException ex) when (directory && IsNonEmptyDirectory(ex))
        {
            return "left in place: " + full;
        }
        return null;
    }

    // Linux ENOTEMPTY is errno 39. Windows ERROR_DIR_NOT_EMPTY is 145. The virtual
    // fixture says "directory not empty". The code must be the whole token: win32=145
    // is not ERROR_NO_SYSTEM_RESOURCES (1450). A late entry keeps the directory.
    private static bool IsNonEmptyDirectory(IOException ex)
    {
        var message = ex.Message;
        return message.Contains("directory not empty", StringComparison.OrdinalIgnoreCase)
            || HasExactCode(message, "errno=", "39")
            || HasExactCode(message, "win32=", "145");
    }

    private static bool HasExactCode(string message, string label, string code)
    {
        var token = label + code;
        var index = 0;
        while ((index = message.IndexOf(token, index, StringComparison.Ordinal)) >= 0)
        {
            var end = index + token.Length;
            if (end >= message.Length || !char.IsAsciiDigit(message[end]))
                return true;
            index = end;
        }
        return false;
    }

    private sealed class NestedRepositoryException : IOException;

    private Dictionary<string, string> Inventory(string root, bool rejectNestedRepository = false)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(Path.GetFullPath(root));
        while (queue.TryDequeue(out var directory))
        {
            foreach (var path in Io.Enumerate(directory))
            {
                if (rejectNestedRepository && CheckpointDelete.IsGitMetadataName(path))
                    throw new NestedRepositoryException();
                if (!Io.PlainlyNotReparsePoint(path)
                    && (Io.LinkTarget(path) is not null || (Io.Attributes(path) & FileAttributes.ReparsePoint) != 0))
                    throw new IOException("linked output");
                // Only normalize real separators. On Unix a literal backslash belongs to
                // the name, and interpreting it as a separator could escape the admitted root.
                var relative = Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');
                if (relative == Ledger) continue;
                if (Io.DirectoryExists(path)) { entries.Add(relative, "directory"); queue.Enqueue(path); }
                else { entries.Add(relative, "file-size:" + Io.Length(path)); }
            }
        }
        return entries;
    }
}
