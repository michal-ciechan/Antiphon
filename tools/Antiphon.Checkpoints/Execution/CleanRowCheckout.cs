using Antiphon.HostCleanup.Checkpoints;
using Antiphon.HostCleanup.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Antiphon.Checkpoints;

internal sealed class CleanRowCheckout
{
    private const string Prefix = "antiphon-clean-source-";
    private const string CheckoutName = "source";
    private const string OwnerName = "owner.json";
    private const string GateName = "cleanup.lock";
    private const string DeletingName = "cleanup-authorized";
    private const string RetainedName = "retained";
    private static readonly Regex DirectoryName = new("^" + Prefix + "[a-f0-9]{32}$", RegexOptions.CultureInvariant);
    private static readonly CheckpointCleanupContext Context = CheckpointCleanupDefaults.Context;
    private static ICheckpointCleanupIo Io => Context.Io;

    // The marker is published before Git can register the worktree. The pre-created
    // empty source directory keeps its identity across a normal worktree add.
    private sealed record Ownership(int Version, ProcessIdentity Owner, string? LeaseId, string Root,
        FilesystemIdentity ParentIdentity, FilesystemIdentity CheckoutIdentity,
        string CommonDirectory, FilesystemIdentity CommonIdentity, string OutputRelative);

    private readonly string _repository;
    private readonly string? _git;
    private readonly Ownership _owner;

    private CleanRowCheckout(string repository, string? git, Ownership owner)
    {
        _repository = repository;
        _git = git;
        _owner = owner;
        Path = System.IO.Path.Combine(owner.Root, CheckoutName);
    }

    public string Path { get; }

    public static CleanRowCheckout Create(string repository, string? git, string project, string outputPath,
        SlotLease lease, TextWriter console, CancellationToken cancellationToken)
    {
        var common = Run(new DriverRequest("git", ["rev-parse", "--path-format=absolute", "--git-common-dir"], repository), git, cancellationToken);
        if (Failure(common) is { } gitFailure) throw new IOException(gitFailure);
        var commonPath = System.IO.Path.GetFullPath(common.Stdout.Trim(), repository);
        var commonIdentity = Identity(commonPath);
        var temp = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(System.IO.Path.GetTempPath()));
        if (!commonIdentity.IsBound || !ContainedCleanup.SafeAncestors(temp))
            throw new IOException("temporary root or Git common directory custody could not be verified");

        Recover(repository, git, temp, commonPath, commonIdentity, console, cancellationToken);
        var root = System.IO.Path.Combine(temp, Prefix + Guid.NewGuid().ToString("N"));
        var path = System.IO.Path.Combine(root, CheckoutName);
        var output = System.IO.Path.GetRelativePath(path, BuildConfinement.LayoutFor(path, project, outputPath).Owned);
        if (Io.CreateExclusiveDirectory(root) != 0)
            throw new IOException("could not allocate private checkout parent: " + root);
        var parentIdentity = Identity(root);
        try
        {
            if (!parentIdentity.IsBound || Io.CreateExclusiveDirectory(path) != 0)
                throw new IOException("could not allocate private checkout directory: " + path);
            var checkoutIdentity = Identity(path);
            var owner = new ProcessIdentityProbe().Current();
            if (!checkoutIdentity.IsBound || owner.StartUtcTicks <= 0)
                throw new IOException("could not bind checkout and owner identities");
            var marker = new Ownership(1, owner, lease.LeaseId, root, parentIdentity, checkoutIdentity,
                commonPath, commonIdentity, output);
            using var file = new FileStream(System.IO.Path.Combine(root, OwnerName), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            JsonSerializer.Serialize(file, marker);
            file.Flush(flushToDisk: true);
            return new CleanRowCheckout(repository, git, marker);
        }
        catch
        {
            // Git has not run. Only erase an empty bound allocation and the file we just opened.
            if (parentIdentity.SameAs(Identity(root)))
            {
                File.Delete(System.IO.Path.Combine(root, OwnerName));
                if (Directory.Exists(path)) Directory.Delete(path, recursive: false);
                Directory.Delete(root, recursive: false);
            }
            throw;
        }
    }

    public string? Add(string sha, CancellationToken cancellationToken)
    {
        if (!DirectoryMatches(_owner.Root, _owner.ParentIdentity) || !DirectoryMatches(Path, _owner.CheckoutIdentity))
            return "detached checkout custody could not be verified: " + Path;
        var added = Run(GitWorktree.Add(_repository, Path, sha), _git, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return Failure(added) ?? (DirectoryMatches(Path, _owner.CheckoutIdentity)
            ? null : "detached checkout custody changed: " + Path);
    }

    public string? Remove(TextWriter console, bool requireSeal, string? custodyRefusal, CheckpointCleanupContext outputContext) =>
        RemoveCore(console, recovering: false, requireSeal, custodyRefusal, outputContext);

    private string? RemoveCore(TextWriter console, bool recovering, bool requireSeal = false, string? custodyRefusal = null,
        CheckpointCleanupContext? outputContext = null)
    {
        string Refused(string detail) => "refused: clean_source_cleanup_failed; " + Path + ": " + detail;
        var root = _owner.Root;
        var gatePath = System.IO.Path.Combine(root, GateName);
        try
        {
            if (!DirectoryMatches(root, _owner.ParentIdentity))
                return Refused("temporary parent custody changed");
            var gateRefusal = SafeWrite.OpenGate(gatePath, SafeWrite.Under(root), out var gate);
            if (gateRefusal is not null || gate is null) return Refused("cleanup gate: " + gateRefusal);
            using (gate)
            {
                if (ReadOwner(root) != _owner || !CommonMatches(_owner.CommonDirectory, _owner.CommonIdentity))
                    return Refused("checkout ownership marker changed");
                if (recovering && (!DeadOwner(_owner.Owner) || CheckoutProcessIsLive(Path)))
                    return Refused("checkout owner or SDK process is still live");
                if (Io.Stat(System.IO.Path.Combine(root, RetainedName)).Kind != "absent")
                    return Refused("output custody refusal was retained");

                var deletingPath = System.IO.Path.Combine(root, DeletingName);
                var deleting = Io.Stat(deletingPath).Kind != "absent";
                if (deleting && (!recovering || ReceiptFile.ReadText(deletingPath) != Path))
                    return Refused("cleanup authorization changed");
                var outputWatch = Stopwatch.StartNew();
                if (Io.Stat(Path).Kind != "absent")
                {
                    if (!DirectoryMatches(Path, _owner.CheckoutIdentity))
                        return Refused("detached checkout custody changed");
                    custodyRefusal ??= CheckOutput(requireSeal, deleting, outputContext ?? Context);
                    if (custodyRefusal is not null)
                    {
                        SafeWrite.Require(SafeWrite.Text(System.IO.Path.Combine(root, RetainedName), custodyRefusal, SafeWrite.Under(root)));
                        return Refused(custodyRefusal);
                    }
                }
                else if (requireSeal)
                    return Refused("output_custody_unverified: checkout disappeared before cleanup");
                outputWatch.Stop();
                if (!deleting)
                {
                    // Record the transition before unlinking any entries. A later
                    // owner can resume an interrupted deletion using exact identities.
                    using var authorization = new FileStream(deletingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    authorization.Write(System.Text.Encoding.UTF8.GetBytes(Path));
                    authorization.Flush(flushToDisk: true);
                }
                var removeWatch = Stopwatch.StartNew();
                (long Entries, long Bytes) removedTree = default;
                if (Io.Stat(Path).Kind != "absent")
                {
                    removedTree = DeleteContents(Path, _owner.CheckoutIdentity);
                    Io.DeleteAnchored(Path, _owner.CheckoutIdentity, directory: true);
                }
                removeWatch.Stop();
                var gitWatch = Stopwatch.StartNew();
                if (IsRegistered())
                {
                    // The tree is already absent; Git now removes only the exact registration.
                    var removed = Run(GitWorktree.Remove(_repository, Path), _git, CancellationToken.None);
                    if (Failure(removed) is { } failure) return Refused(failure);
                }
                gitWatch.Stop();
                console.WriteLine(FormattableString.Invariant(
                    $"CLEAN SOURCE cleanup output-check={outputWatch.Elapsed.TotalSeconds:F3}s tree-unlink={removeWatch.Elapsed.TotalSeconds:F3}s git-unregister={gitWatch.Elapsed.TotalSeconds:F3}s entries={removedTree.Entries} bytes={removedTree.Bytes}"));
                var markerPath = System.IO.Path.Combine(root, OwnerName);
                Io.DeleteAnchored(deletingPath, Identity(deletingPath), directory: false);
                Io.DeleteAnchored(markerPath, Identity(markerPath), directory: false);
            }
            Io.DeleteAnchored(gatePath, Identity(gatePath), directory: false);
            Io.DeleteAnchored(root, _owner.ParentIdentity, directory: true);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        { return Refused(ex.Message); }
    }

    private bool IsRegistered()
    {
        var result = Run(new DriverRequest("git", ["worktree", "list", "--porcelain", "-z"], _repository), _git, CancellationToken.None);
        if (Failure(result) is { } failure) throw new IOException(failure);
        return result.Stdout.Split('\0').Any(field => field.StartsWith("worktree ", StringComparison.Ordinal)
            && RunOwnershipStore.SamePath(field["worktree ".Length..], Path, Context));
    }

    private string? CheckOutput(bool requireSeal, bool deleting, CheckpointCleanupContext outputContext)
    {
        var output = System.IO.Path.GetFullPath(_owner.OutputRelative, Path);
        if (!Context.IsStrictlyInside(Path, output))
            return "output_custody_unverified: output is outside checkout " + output;
        if (Io.Stat(output).Kind == "absent")
            return requireSeal ? "output_custody_unverified: missing output " + output : null;
        if (!ContainedCleanup.SafeAncestors(output))
            return "output_custody_unverified: linked output " + output;
        if (!deleting && OwnedOutputLedger.HasSeal(output))
            return new CheckpointOutputLedger(outputContext).CheckForReceipt(output);
        if (requireSeal) return "output_custody_unverified: missing ledger " + output;
        // A failing or killed child may leave an unsealed partial output. No
        // receipt can use it. Only plain files and directories may be reclaimed.
        var pending = new Stack<string>();
        pending.Push(output);
        while (pending.TryPop(out var directory))
        {
            foreach (var entry in Io.ListAnchored(directory))
            {
                var full = System.IO.Path.Combine(directory, entry.Name);
                if (entry.Kind == "directory") pending.Push(full);
                else if (entry.Kind != "file" || OutputCustody.Stat(full) is not { IsRegular: true, Links: 1 })
                    return "output_custody_unverified: unsealed entry " + full;
            }
        }
        return null;
    }

    private (long Entries, long Bytes) DeleteContents(string directory, FilesystemIdentity expected)
    {
        if (!DirectoryMatches(_owner.Root, _owner.ParentIdentity) || !DirectoryMatches(directory, expected))
            throw new IOException("anchored-identity-changed: " + directory);
        long entries = 0, bytes = 0;
        foreach (var entry in Io.ListAnchored(directory))
        {
            var full = System.IO.Path.Combine(directory, entry.Name);
            var childDirectory = entry.Kind == "directory";
            var device = entry.Device;
            var inode = entry.Inode;
            // Windows enumeration supplies the name and kind. Bind that exact name
            // through the no-follow custody open before passing it to anchored unlink.
            if (inode == 0)
            {
                var observed = Io.CustodyStat(full);
                if (observed.Kind != entry.Kind) throw new IOException("anchored-kind-changed: " + full);
                device = observed.Device;
                inode = observed.Inode;
            }
            if (inode == 0 || device != expected.Volume)
                throw new IOException("unbound or foreign volume entry: " + full);
            if (childDirectory)
            {
                var identity = Identity(full);
                if (identity.Volume != device || identity.FileId != inode)
                    throw new IOException("anchored-identity-changed: " + full);
                var nested = DeleteContents(full, identity);
                entries += nested.Entries;
                bytes += nested.Bytes;
            }
            if (!expected.SameAs(Identity(directory)))
                throw new IOException("anchored-identity-changed: " + directory);
            Io.UnlinkAnchored(directory, entry.Name, childDirectory, device, inode);
            entries++;
            bytes += entry.Size;
        }
        return (entries, bytes);
    }

    private static void Recover(string repository, string? git, string temp, string commonPath, FilesystemIdentity commonIdentity,
        TextWriter console, CancellationToken cancellationToken)
    {
        foreach (var root in Directory.EnumerateDirectories(temp, Prefix + "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!DirectoryName.IsMatch(System.IO.Path.GetFileName(root)) || !ContainedCleanup.SafeAncestors(root))
                continue;
            var owner = ReadOwner(root);
            if (owner is null || !owner.CommonIdentity.SameAs(commonIdentity)
                || !RunOwnershipStore.SamePath(owner.CommonDirectory, commonPath, Context) || !DeadOwner(owner.Owner))
                continue;
            var retired = new CleanRowCheckout(repository, git, owner);
            var refusal = retired.RemoveCore(console, recovering: true);
            console.WriteLine(refusal ?? "CLEAN SOURCE recovered checkout=" + retired.Path);
        }
    }

    private static bool CheckoutProcessIsLive(string checkout)
    {
        // Windows children are assigned to kill-on-close jobs. A Linux SDK child
        // can outlive its row owner, so defer when it still has the checkout cwd.
        if (!OperatingSystem.IsLinux()) return false;
        var source = new LinuxFileUseSource();
        var scanned = 0;
        foreach (var pid in source.Processes())
        {
            if (++scanned > 4096) return true;
            var process = "/proc/" + pid;
            if (Io.Stat(process).Owner != Io.Owner) continue;
            try
            {
                var cwd = source.Link(process + "/cwd");
                if (cwd is not null && (cwd == checkout || Context.IsStrictlyInside(checkout, cwd))) return true;
                // Git add/remove starts in the caller tree but carries the exact
                // checkout as an argument. Its owner can die between registration
                // and checkout while Git itself still owns the write.
                var args = source.Read(process + "/cmdline", 64 * 1024).Split('\0');
                if (args.Contains(checkout, StringComparer.Ordinal)) return true;
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        return scanned == 0;
    }

    private static bool DeadOwner(ProcessIdentity? owner) =>
        new ProcessIdentityProbe().Observe(owner).Verdict is ProcessVerdict.Dead or ProcessVerdict.ReusedPid;

    private static Ownership? ReadOwner(string root)
    {
        try
        {
            var marker = JsonSerializer.Deserialize<Ownership>(ReceiptFile.ReadText(System.IO.Path.Combine(root, OwnerName)));
            return marker is { Version: 1, Owner: not null, CommonDirectory.Length: > 0, OutputRelative.Length: > 0 }
                && RunOwnershipStore.SamePath(marker.Root, root, Context)
                && Context.IsStrictlyInside(System.IO.Path.Combine(root, CheckoutName),
                    System.IO.Path.GetFullPath(marker.OutputRelative, System.IO.Path.Combine(root, CheckoutName)))
                && DirectoryMatches(root, marker.ParentIdentity) ? marker : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        { return null; }
    }

    private static bool CommonMatches(string path, FilesystemIdentity identity) =>
        identity.SameAs(Identity(path));

    private static bool DirectoryMatches(string path, FilesystemIdentity identity) =>
        ContainedCleanup.SafeAncestors(path) && identity.SameAs(Identity(path));

    private static FilesystemIdentity Identity(string path) => FilesystemIdentityReader.Read(Io, path);

    private static string? Failure(CheckpointProcessRunner.Result result) =>
        result.TimedOut ? "git worktree command timed out" : result.Exit == 0 ? null
        : string.IsNullOrWhiteSpace(result.Stderr) ? "git worktree exit " + result.Exit : result.Stderr.Trim();

    private static CheckpointProcessRunner.Result Run(DriverRequest request, string? git, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(git ?? request.FileName) { WorkingDirectory = request.WorkingDirectory };
        start.Environment.Remove("GIT_COMMON_DIR");
        start.Environment.Remove("GIT_OBJECT_DIRECTORY");
        start.Environment.Remove("GIT_ALTERNATE_OBJECT_DIRECTORIES");
        foreach (var argument in request.Arguments)
            start.ArgumentList.Add(argument);
        return CheckpointProcessRunner.Run(start, 120_000, git: true, cancellationToken);
    }
}
