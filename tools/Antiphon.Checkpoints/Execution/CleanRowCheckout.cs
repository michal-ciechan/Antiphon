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
    private const string PendingOwnerName = "owner.pending";
    private const string GitdirName = "gitdir";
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
        string CommonDirectory, FilesystemIdentity CommonIdentity, string OutputRelative, Registration? Registration = null);

    private sealed record Registration(string Id, FilesystemIdentity Directory, FilesystemIdentity Gitdir, string BackPointer);

    private readonly string _repository;
    private readonly string? _git;
    private Ownership _owner;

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
            var marker = new Ownership(2, owner, lease.LeaseId, root, parentIdentity, checkoutIdentity,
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
        if (!DirectoryMatches(Path, _owner.CheckoutIdentity) || !DirectoryMatches(_owner.Root, _owner.ParentIdentity))
            return "detached checkout custody changed: " + Path;
        BindRegistration();
        cancellationToken.ThrowIfCancellationRequested();
        return Failure(added) ?? (_owner.Registration is not null
            ? null : "detached checkout registration could not be bound: " + Path);
    }

    public string? Remove(TextWriter console, bool requireSeal, string? custodyRefusal, CheckpointCleanupContext outputContext,
        Action<string>? registrationVerified, Func<string, ulong, ulong>? mountId) =>
        RemoveCore(console, recovering: false, requireSeal, custodyRefusal, outputContext, registrationVerified, mountId);

    private string? RemoveCore(TextWriter console, bool recovering, bool requireSeal = false, string? custodyRefusal = null,
        CheckpointCleanupContext? outputContext = null, Action<string>? registrationVerified = null,
        Func<string, ulong, ulong>? mountId = null)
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
                var checkoutPresent = Io.Stat(Path).Kind != "absent";
                var original = checkoutPresent && DirectoryMatches(Path, _owner.CheckoutIdentity);
                var replaced = checkoutPresent && !original;
                if (replaced && (!deleting || _owner.Registration is null))
                    return Refused("cleanup_refused: detached checkout custody changed");
                if (original)
                {
                    // An interrupted Git add, or a version 1 marker, can be
                    // recovered only while the original checkout still supplies
                    // both sides of the registration link.
                    if (!deleting) BindRegistration();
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
                if (original)
                {
                    removedTree = DeleteContents(Path, _owner.CheckoutIdentity);
                    Io.DeleteAnchored(Path, _owner.CheckoutIdentity, directory: true);
                }
                removeWatch.Stop();
                var gitWatch = Stopwatch.StartNew();
                Unregister(resuming: deleting, registrationVerified);
                gitWatch.Stop();
                if (replaced || Io.Stat(Path).Kind != "absent")
                    return Refused("cleanup_refused: replacement checkout preserved");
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
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
        { return Refused(ex.Message); }
    }

    private void BindRegistration()
    {
        if (_owner.Registration is not null) return;
        var checkoutPointer = System.IO.Path.Combine(Path, ".git");
        if (Io.Stat(checkoutPointer).Kind == "absent") return;
        var (text, _) = ReadPointer(checkoutPointer);
        const string prefix = "gitdir: ";
        if (!text.StartsWith(prefix, StringComparison.Ordinal))
            throw new IOException("invalid checkout Git pointer: " + checkoutPointer);

        var directory = PointerPath(text[prefix.Length..], Path);
        var id = System.IO.Path.GetFileName(directory);
        if (!RegistrationId(id) || !RunOwnershipStore.SamePath(System.IO.Path.GetDirectoryName(directory)!, WorktreesDirectory, Context))
            throw new IOException("checkout registration is outside the Git worktrees directory: " + checkoutPointer);
        var identity = Identity(directory);
        if (!DirectoryMatches(directory, identity) || !CommonMatches(_owner.CommonDirectory, _owner.CommonIdentity))
            throw new IOException("registration directory custody could not be bound: " + directory);

        var (backPointer, pointerIdentity) = ReadPointer(System.IO.Path.Combine(directory, GitdirName));
        if (!BackPointerMatches(directory, backPointer) || !DirectoryMatches(Path, _owner.CheckoutIdentity)
            || !DirectoryMatches(directory, identity) || !DirectoryMatches(_owner.Root, _owner.ParentIdentity))
            throw new IOException("registration does not bind the original checkout: " + directory);

        var bound = _owner with { Version = 2, Registration = new Registration(id, identity, pointerIdentity, backPointer) };
        var pending = System.IO.Path.Combine(_owner.Root, PendingOwnerName);
        if (Io.Stat(pending).Kind != "absent")
            Io.DeleteAnchored(pending, Identity(pending), directory: false);
        using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(file, bound);
            file.Flush(flushToDisk: true);
        }
        File.Move(pending, System.IO.Path.Combine(_owner.Root, OwnerName), overwrite: true);
        _owner = bound;
    }

    private void Unregister(bool resuming, Action<string>? registrationVerified)
    {
        if (_owner.CheckoutIdentity.SameAs(Identity(Path)))
            throw new IOException("original checkout is still at its registered path");
        if (_owner.Registration is not { } registration)
        {
            if (IsRegistered())
                throw new IOException("checkout registration was never bound");
            return;
        }
        if (!RegistrationId(registration.Id))
            throw new IOException("invalid Git worktree id in ownership marker");
        var directory = System.IO.Path.Combine(WorktreesDirectory, registration.Id);
        if (Io.Stat(directory).Kind == "absent") return;
        RequireRegistrationDirectory();
        var pointer = System.IO.Path.Combine(directory, GitdirName);
        if (!resuming || Io.Stat(pointer).Kind != "absent")
        {
            RequireBackPointer();
            DeleteContents(directory, registration.Directory, skipEntry: GitdirName, verified: registrationVerified);
            RequireBackPointer();
            Io.DeleteAnchored(pointer, registration.Gitdir, directory: false);
        }
        // If a previous cleanup reached the pointer unlink, only an empty
        // registration directory can remain. This unlink is non-recursive.
        Io.DeleteAnchored(directory, registration.Directory, directory: true);

        void RequireRegistrationDirectory()
        {
            if (!CommonMatches(_owner.CommonDirectory, _owner.CommonIdentity) || !DirectoryMatches(directory, registration.Directory)
                || _owner.CheckoutIdentity.SameAs(Identity(Path)))
                throw new IOException("registration custody changed: " + directory);
        }

        void RequireBackPointer()
        {
            RequireRegistrationDirectory();
            var (text, identity) = ReadPointer(pointer);
            if (!registration.Gitdir.SameAs(identity) || text != registration.BackPointer || !BackPointerMatches(directory, text))
                throw new IOException("registration Git pointer changed: " + pointer);
        }
    }

    private string WorktreesDirectory => System.IO.Path.Combine(_owner.CommonDirectory, "worktrees");

    private bool BackPointerMatches(string directory, string pointer) =>
        RunOwnershipStore.SamePath(PointerPath(pointer, directory),
            System.IO.Path.Combine(Path, ".git"), Context);

    private static string PointerPath(string pointer, string directory)
    {
        try { return System.IO.Path.GetFullPath(pointer.TrimEnd('\r', '\n'), directory); }
        catch (ArgumentException ex) { throw new IOException("malformed Git pointer in " + directory, ex); }
    }

    private static bool RegistrationId(string id) =>
        AnchoredDelete.EntryNameSafe(windows: true, id) && id is not ("." or "..");

    private static (string Text, FilesystemIdentity Identity) ReadPointer(string path)
    {
        var identity = Identity(path);
        if (!identity.IsBound || !ContainedCleanup.SafeAncestors(path) || Io.Stat(path).Kind != "file")
            throw new IOException("Git pointer custody could not be bound: " + path);
        var text = ReceiptFile.ReadText(path);
        if (!identity.SameAs(Identity(path)) || text.TrimEnd('\r', '\n').IndexOfAny(['\r', '\n', '\0']) >= 0)
            throw new IOException("Git pointer changed or is malformed: " + path);
        return (text, identity);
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

    private (long Entries, long Bytes) DeleteContents(string directory, FilesystemIdentity expected, string? skipEntry = null,
        Action<string>? verified = null)
    {
        if (!DirectoryMatches(_owner.Root, _owner.ParentIdentity) || !DirectoryMatches(directory, expected))
            throw new IOException("anchored-identity-changed: " + directory);
        verified?.Invoke(directory);
        long entries = 0, bytes = 0;
        foreach (var entry in Io.ListAnchored(directory))
        {
            if (string.Equals(entry.Name, skipEntry, Context.PathComparison)) continue;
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
            return marker is { Version: 1 or 2, Owner: not null, CommonDirectory.Length: > 0, OutputRelative.Length: > 0 }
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
