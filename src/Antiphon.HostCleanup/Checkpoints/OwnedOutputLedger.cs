using Antiphon.HostCleanup.Checkpoints;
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
    public string? CheckForReceipt(string root)
    {
        var ledgerPath = Path.Combine(root, Ledger);
        try
        {
            if (SafeWrite.Preflight(root, [root]) is { } preflight) return Unverified(root, preflight);
            if (!Io.FileExists(ledgerPath)) return Unverified(ledgerPath, "output-ledger-missing");
            if (SafeWrite.WasCreated(root) && (!SafeWrite.MatchesIdentity(root) || !SafeWrite.MatchesCreation(ledgerPath)))
                return Unverified(ledgerPath, "output-ledger-mismatch");
            var expected = JsonSerializer.Deserialize<Dictionary<string, string>>(ReceiptFile.ReadText(context, ledgerPath));
            if (expected is null || expected.Count == 0) return Unverified(ledgerPath, "output-ledger-incomplete");
            var actual = Inventory(root);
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
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return Unverified(root, ex.Message); }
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

    public string? Check(string root) => Check(root, trackedChecked: false);

    private string? Check(string root, bool trackedChecked)
    {
        try
        {
            var preflight = SafeWrite.Preflight(root, [root], null, null, tracked: !trackedChecked);
            if (preflight is not null) return preflight;
            if (!Io.FileExists(Path.Combine(root, Ledger))) return "output-ledger-missing";
            if (!SafeWrite.WasCreated(root)) return "output-memory-authority-missing; left in place: " + root + "; remove it manually";
            if (!SafeWrite.MatchesIdentity(root)) return "output-identity-mismatch; left in place: " + root;
            var actual = Inventory(root);
            foreach (var path in actual.Keys.Append(Ledger))
                if (!SafeWrite.MatchesCreation(Path.Combine(root, path)))
                    return "output-ledger-mismatch; left in place: " + Path.Combine(root, path);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return "output-inventory-failed"; }
    }

    public string? Remove(string root, bool dryRun = false) => Remove(root, dryRun, trackedChecked: false);

    // One tracked-path lookup per removal (owner decision 2026-12-17): the root's, made by Check unless the delete
    // that called this already made it (trackedChecked). An entry is under the root, so the root's answer covers it;
    // every entry still gets its link and containment preflight and its creation-record check.
    internal string? Remove(string root, bool dryRun, bool trackedChecked)
    {
        var refusal = Check(root, trackedChecked);
        if (refusal is not null || dryRun) return refusal;
        // No recursive deletion: an unrecorded late addition keeps its directory alive.
        var entries = Inventory(root).Keys.Append(Ledger).OrderByDescending(path => path.Count(c => c == '/')).ToList();
        foreach (var relative in entries.Where(path => !Io.DirectoryExists(Path.Combine(root, path))))
        {
            var stopped = DeleteRecorded(root, Path.Combine(root, relative), directory: false);
            if (stopped is not null) return stopped;
        }
        foreach (var relative in entries.Where(path => Io.DirectoryExists(Path.Combine(root, path))))
        {
            var stopped = DeleteRecorded(root, Path.Combine(root, relative), directory: true);
            if (stopped is not null) return stopped;
        }
        return DeleteRecorded(root, root, directory: true);
    }

    private string? DeleteRecorded(string root, string full, bool directory)
    {
        // CARD-1520: the persisted refusal must keep which gate stopped the
        // unlink. Preflight already names tracked, link, and git outcomes.
        // A content or creation-record mismatch is a different fact.
        var stage = directory ? "directory" : "file";
        if (SafeWrite.Preflight(root, [full], null, null, tracked: false) is { } preflight)
            return PerEntryRefusal(full, stage, "preflight=" + preflight);
        if (!SafeWrite.MatchesCreation(full))
            return PerEntryRefusal(full, stage, "content-or-creation-record-mismatch");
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

    private static string PerEntryRefusal(string full, string stage, string detail) =>
        "left in place: " + full + "; stage=" + stage + "; " + detail;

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

    private Dictionary<string, string> Inventory(string root)
    {
        var entries = new Dictionary<string, string>(StringComparer.Ordinal);
        var queue = new Queue<string>();
        queue.Enqueue(Path.GetFullPath(root));
        while (queue.TryDequeue(out var directory))
        {
            foreach (var path in Io.Enumerate(directory))
            {
                if (!Io.PlainlyNotReparsePoint(path)
                    && (Io.LinkTarget(path) is not null || (Io.Attributes(path) & FileAttributes.ReparsePoint) != 0))
                    throw new IOException("linked output");
                var relative = Path.GetRelativePath(root, path).Replace('\\', '/');
                if (relative == Ledger) continue;
                if (Io.DirectoryExists(path)) { entries.Add(relative, "directory"); queue.Enqueue(path); }
                else { entries.Add(relative, "file-size:" + Io.Length(path)); }
            }
        }
        return entries;
    }
}
