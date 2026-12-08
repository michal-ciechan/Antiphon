using Antiphon.SessionRunner.Contracts;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.SessionRunner;

// Inventory and disposition use the same native type/identity facts. No special
// file is read, and each regular file is hashed through its held no-follow handle.
internal static class RunnerWorkspaceNoFollowDelete
{
    internal sealed record Entry(string Path, bool Directory, string? Hash, string? Identity = null, long Size = -1,
        string? WriteStamp = null, DateTime? ModifiedUtc = null);
    internal sealed class Refusal(string reason, string path) : IOException(reason + ": " + path)
    {
        internal string Reason { get; } = reason;
    }
    private sealed record Metadata(string Identity, bool Directory, bool Regular, long Size, string WriteStamp,
        DateTime? ModifiedUtc = null, int Kind = 0, long Device = 0);
    internal sealed record LinuxLeaf(string ParentIdentity, ulong Mount, string Identity, string WriteStamp,
        int Kind, long Size, DateTime ModifiedUtc);
    private sealed class InventoryBudget(bool metadataOnly)
    {
        internal int Entries;
        internal long Bytes;
        internal void Add(Metadata info, string path)
        {
            if (++Entries > 100_000 || (Bytes += info.Size) > (metadataOnly ? 20L << 30 : 1L << 30))
                throw new Refusal("unproven_content", path + " (inventory limit)");
        }
    }

    internal static string Identity(string path, bool directStore = false)
    {
        if (OperatingSystem.IsWindows())
        {
            using var ancestors = PinWindowsParents(path);
            using var handle = OpenNoFollow(path);
            return WindowsMetadata(handle, path).Identity;
        }
        using var fd = OpenLinuxPath(path);
        return LinuxMetadata(fd.DangerousGetHandle().ToInt32(), directStore: directStore).Identity;
    }

    internal static LinuxLeaf ReadLinuxLeaf(string path, Func<int, string, ulong?>? readMount = null,
        bool requireReadableRegular = false)
    {
        using var parent = OpenLinuxPath(Path.GetDirectoryName(path)!);
        var fd = parent.DangerousGetHandle().ToInt32();
        var name = Path.GetFileName(path);
        var mountReader = readMount ?? TempSweepNative.MountId;
        using var leaf = OpenLinuxEntry(fd, name, pathOnly: true);
        var proof = ReadLinuxLeaf(fd, name, leaf, mountReader);
        if (requireReadableRegular && proof.Kind == 0x8000)
        {
            using var readable = OpenLinuxEntry(fd, name);
            if (ReadLinuxLeaf(fd, name, readable, mountReader) != proof)
                Changed(path);
        }
        return proof;
    }

    private static LinuxLeaf ReadLinuxLeaf(int fd, string name, SafeFileHandle held, Func<int, string, ulong?> readMount)
    {
        var parent = LinuxMetadata(fd);
        var mount = ParentMount(fd, name, readMount);
        var opened = LinuxMetadata(held.DangerousGetHandle().ToInt32());
        CheckMount(fd, name, opened, parent.Device, mount, readMount);
        if (readMount(held.DangerousGetHandle().ToInt32(), "") != mount || LinuxMetadata(fd, name) != opened)
            Changed(name);
        return new(parent.Identity, mount, opened.Identity, opened.WriteStamp, opened.Kind, opened.Size, opened.ModifiedUtc!.Value);
    }

    internal static void DeleteLinuxLeaf(string path, LinuxLeaf expected, Func<int, string, ulong?>? readMount = null,
        Action? confirmBeforeUnlink = null)
    {
        using var parent = OpenLinuxPath(Path.GetDirectoryName(path)!);
        var fd = parent.DangerousGetHandle().ToInt32();
        var name = Path.GetFileName(path);
        using var leaf = OpenLinuxEntry(fd, name, pathOnly: expected.Kind != 0x8000);
        var mountReader = readMount ?? TempSweepNative.MountId;
        confirmBeforeUnlink?.Invoke();
        if (ReadLinuxLeaf(fd, name, leaf, mountReader) != expected) Changed(name);
        using var namedParent = OpenLinuxPath(Path.GetDirectoryName(path)!);
        var namedFd = namedParent.DangerousGetHandle().ToInt32();
        if (LinuxMetadata(namedFd).Identity != expected.ParentIdentity || mountReader(namedFd, "") != expected.Mount)
            Changed(path);
        UnlinkLinux(fd, name, directory: false);
    }

    internal static bool IsLinuxEntryAbsent(string path)
    {
        using var parent = OpenLinuxPath(Path.GetDirectoryName(path)!);
        var fd = parent.DangerousGetHandle().ToInt32();
        var name = Path.GetFileName(path);
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (fstatat(fd, name, buffer, 0x100) == 0)
                return false;
            var error = Marshal.GetLastPInvokeError();
            return error == 2 ? true : throw Failure("stat", path, error);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    internal static string ReadLinuxGitDirPointer(string path)
    {
        const int limit = 4096;
        using var parent = OpenLinuxPath(Path.GetDirectoryName(path)!);
        var fd = parent.DangerousGetHandle().ToInt32();
        var name = Path.GetFileName(path);
        var listed = LinuxMetadata(fd, name);
        var mount = ParentMount(fd, name, TempSweepNative.MountId);
        CheckMount(fd, name, listed, LinuxMetadata(fd).Device, mount, TempSweepNative.MountId);
        if (!listed.Regular || listed.Size is < 1 or > limit)
            throw new Refusal("registration_changed", path);
        using var handle = OpenLinuxEntry(fd, name);
        var opened = handle.DangerousGetHandle().ToInt32();
        if (LinuxMetadata(opened) != listed || TempSweepNative.MountId(opened, "") != mount)
            Changed(path);
        using var stream = new FileStream(handle, FileAccess.Read);
        var bytes = new byte[limit + 1];
        var length = stream.ReadAtLeast(bytes, bytes.Length, false);
        if (length != listed.Size || LinuxMetadata(opened) != listed || LinuxMetadata(fd, name) != listed)
            Changed(path);
        return new System.Text.UTF8Encoding(false, true).GetString(bytes, 0, length);
    }

    private static ulong ParentMount(int fd, string name, Func<int, string, ulong?> readMount) =>
        readMount(fd, "") ?? throw new Refusal("mount_unknown", name);

    private static void CheckMount(int fd, string name, Metadata entry, long device, ulong mount,
        Func<int, string, ulong?> readMount)
    {
        if (entry.Device != device || readMount(fd, name) != mount)
            throw new Refusal("mount_boundary", name);
    }

    private static void UnlinkLinux(int parent, string name, bool directory)
    {
        if (unlinkat(parent, name, directory ? 0x200 : 0) != 0)
            throw Failure("unlink", name);
    }

    // C1032_TransportRequiredPayload exercises unreadable registration and a Linux link.
    // The read is bounded to 128 bytes and shares S5's pinned path/type metadata.
    internal static Guid ReadStoreGuid(string path, bool directStore = false)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path)) throw new IOException("registration path");
        if (OperatingSystem.IsWindows())
        {
            using var parents = PinWindowsParents(path);
            using var handle = OpenNoFollow(path);
            var metadata = WindowsMetadata(handle, path);
            return ReadGuid(handle, metadata, () => WindowsMetadata(handle, path));
        }
        using var parent = OpenLinuxPath(Path.GetDirectoryName(path)!);
        var fd = parent.DangerousGetHandle().ToInt32(); var name = Path.GetFileName(path);
        var listed = LinuxMetadata(fd, name, directStore);
        if (!listed.Regular || listed.Size > 128) throw new IOException("registration type or size");
        using var file = OpenLinuxEntry(fd, name);
        var opened = LinuxMetadata(file.DangerousGetHandle().ToInt32(), directStore: directStore);
        if (opened != listed) throw new IOException("registration changed");
        return ReadGuid(file, opened, () => LinuxMetadata(file.DangerousGetHandle().ToInt32(), directStore: directStore));
    }

    private static Guid ReadGuid(SafeFileHandle file, Metadata before, Func<Metadata> after)
    {
        if (!before.Regular || before.Size is < 1 or > 128) throw new IOException("registration type or size");
        // FileStream owns the supplied handle; callers also dispose it on failure before this point.
        using var stream = new FileStream(file, FileAccess.Read);
        var bytes = new byte[129]; var count = 0;
        while (count < bytes.Length)
        {
            var read = stream.Read(bytes, count, bytes.Length - count);
            if (read == 0) break;
            count += read;
        }
        if (count > 128 || count != before.Size || after() != before
            || !Guid.TryParse(System.Text.Encoding.ASCII.GetString(bytes, 0, count).Trim(), out var store) || store == Guid.Empty)
            throw new IOException("registration invalid or changed");
        return store;
    }

    internal static void RequireNoLinuxRepositoryAncestors(string path, string worktreeRoot,
        IReadOnlySet<string>? trackedProjects = null)
    {
        if (path == worktreeRoot)
            return;
        for (var entry = path; ; )
        {
            var parent = Path.GetDirectoryName(entry);
            if (parent is null || parent.Length < worktreeRoot.Length)
                throw new Refusal("unproven_content", path);
            var name = Path.GetFileName(entry);
            // A partial selection cannot establish the contents of a refs directory.
            if (entry != path && name == "refs")
                throw new Refusal("protected_repository", entry);
            using var handle = OpenLinuxPath(parent);
            var fd = handle.DangerousGetHandle().ToInt32();
            var relative = Path.GetRelativePath(worktreeRoot, entry);
            var trackedOutputAncestor = entry != path && trackedProjects?.Contains(relative) == true
                && Path.GetRelativePath(entry, path).Split('/', 2)[0] is ("obj" or "bin");
            RequireNoLinuxGitEntry(relative, LinuxMetadata(fd, name), trackedOutputAncestor: trackedOutputAncestor);
            RequireNoLinuxGitMetadata(fd, parent, Path.GetRelativePath(worktreeRoot, parent),
                allowRepositoryRoot: parent == worktreeRoot);
            if (parent == worktreeRoot)
                return;
            entry = parent;
        }
    }

    private static bool IsCheckpointProjectIntermediate(string path)
    {
        var name = Path.GetFileName(path);
        var parent = Path.GetDirectoryName(path);
        return name.Length > 4 && HasGitSuffix(name) && Path.GetFileName(parent) == "obj"
            && IsCheckpointArtifactsOutput(parent);
    }

    private static bool HasGitSuffix(string name) => name.EndsWith(".git", StringComparison.OrdinalIgnoreCase);

    private static bool IsCheckpointOutput(string? name) =>
        name is { Length: > 4 } && name.StartsWith("bin-", StringComparison.Ordinal);

    private static bool IsCheckpointArtifactsOutput(string? path)
    {
        var artifacts = Path.GetDirectoryName(path);
        return Path.GetFileName(path) is ("obj" or "bin") && Path.GetFileName(artifacts) == "artifacts"
            && IsCheckpointOutput(Path.GetFileName(Path.GetDirectoryName(artifacts)));
    }

    private static bool IsLooseObjectFanout(string? name) => name is { Length: 2 } && name.All(Uri.IsHexDigit);

    private static bool IsLooseObjectPath(string name, string path) =>
        name.Length is (38 or 62) && name.All(Uri.IsHexDigit)
        && IsLooseObjectFanout(Path.GetFileName(Path.GetDirectoryName(path)));

    private static void RequireNoLinuxGitEntry(string path, Metadata info, bool allowGitPointer = false,
        bool registration = false, bool trackedOutputAncestor = false)
    {
        var name = Path.GetFileName(path);
        // Git can borrow a markerless object store and resolve a fanout link into another selected path.
        if (name is "objects" or "packed-refs"
            || !registration && name is ("commondir" or "gitdir")
            || name == "refs" && !info.Directory
            || HasGitSuffix(name)
                && !(allowGitPointer && !registration && name == ".git" && info.Regular)
                && !(info.Directory && (IsCheckpointProjectIntermediate(path)
                    || name.Length > 4 && trackedOutputAncestor))
            || name == "alternates" && Path.GetFileName(Path.GetDirectoryName(path)) == "info"
            || info.Kind == 0xa000 && IsLooseObjectFanout(name)
            || IsLooseObjectPath(name, path)
            || Path.GetExtension(name) is ".pack" or ".idx" or ".rev" or ".bitmap")
            throw new Refusal("protected_repository", path);
    }

    private static void RequireNoLinuxGitMetadata(int fd, string path, string repositoryPath,
        bool allowRepositoryRoot = false, bool registration = false)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            bool HasEntry(string name)
            {
                if (fstatat(fd, name, buffer, 0x100) == 0) // AT_SYMLINK_NOFOLLOW
                    return true;
                var error = Marshal.GetLastPInvokeError();
                if (error == 2) // ENOENT
                    return false;
                throw Failure("stat", Path.Combine(path, name), error);
            }

            bool IsDirectory() => (Marshal.ReadInt32(buffer, 24) & 0xf000) == 0x4000;

            bool HasProtectedRefs() => HasEntry("refs")
                && (!IsDirectory() || HasEntry("HEAD")
                    || IsCheckpointOutput(Path.GetFileName(repositoryPath)) && !(HasEntry("artifacts") && IsDirectory()));

            if ((!allowRepositoryRoot || registration) && HasEntry(".git")
                || !registration && (HasEntry("commondir") || HasEntry("gitdir") || HasProtectedRefs())
                || HasEntry("objects") || HasEntry("packed-refs")
                || HasGitSuffix(Path.GetFileName(repositoryPath)) && (HasEntry("HEAD") || HasEntry("pack") || HasEntry("info"))
                || Path.GetFileName(path) == "info" && HasEntry("alternates"))
                throw new Refusal("protected_repository", path);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static void RequireBuildReferenceDirectory(string path, IReadOnlySet<string>? trackedProjects)
    {
        // Checkpoint builds can also emit refs directly beside their artifacts directory.
        var parent = Path.GetDirectoryName(path);
        if (IsCheckpointOutput(Path.GetFileName(parent)))
            return;
        for (; !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
        {
            if (IsCheckpointArtifactsOutput(parent)
                || Path.GetFileName(parent) is ("obj" or "bin")
                    && trackedProjects?.Contains(Path.GetDirectoryName(parent) ?? "") == true)
                return;
        }
        throw new Refusal("protected_repository", path);
    }

    private static void RequireReferenceAssembly(string path, Metadata info)
    {
        if (!info.Regular || Path.GetExtension(path).ToLowerInvariant() is not (".dll" or ".pdb" or ".xml"))
            throw new Refusal("protected_repository", path);
    }

    private static void RequireReferenceAssemblyHeader(SafeFileHandle handle, string path)
    {
        // A loose Git ref can use these extensions. Read the format signature through the held handle.
        Span<byte> header = stackalloc byte[8];
        var signature = header[..RandomAccess.Read(handle, header, 0)];
        var assemblyOutput = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".dll" => signature.StartsWith("MZ"u8),
            ".pdb" => signature.StartsWith("BSJB"u8),
            ".xml" => signature.StartsWith("<?xml"u8) || signature.StartsWith("<doc"u8)
                || signature.StartsWith("\uFEFF<?xml"u8) || signature.StartsWith("\uFEFF<doc"u8),
            _ => false
        };
        if (!assemblyOutput)
            throw new Refusal("protected_repository", path);
    }

    internal static async Task<Entry[]> InventoryAsync(string root, string? expectedIdentity, CancellationToken ct,
        bool allowLinks = false, bool metadataOnly = false, Func<int, string, ulong?>? readMount = null,
        Func<string, bool>? refuseEntry = null, string? protectRepositoriesUnder = null, bool registration = false,
        IReadOnlySet<string>? trackedProjects = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var entries = new List<Entry>(); var budget = new InventoryBudget(metadataOnly);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var ancestors = PinWindowsParents(root);
                using var handle = OpenNoFollow(root);
                var info = WindowsMetadata(handle, root);
                if (!info.Directory || expectedIdentity is not null && info.Identity != expectedIdentity) Changed(root);
                await WalkWindowsAsync(root, "", entries, budget, deadline.Token);
            }
            else
            {
                var mountReader = readMount ?? TempSweepNative.MountId;
                var full = Path.GetFullPath(root);
                if (protectRepositoriesUnder is not null)
                    RequireNoLinuxRepositoryAncestors(full, protectRepositoriesUnder, trackedProjects);
                var name = Path.GetFileName(full);
                using var parent = OpenLinuxPath(Path.GetDirectoryName(full)!);
                var parentFd = parent.DangerousGetHandle().ToInt32();
                var mount = ParentMount(parentFd, name, mountReader);
                var device = LinuxMetadata(parentFd).Device;
                var listed = LinuxMetadata(parentFd, name);
                CheckMount(parentFd, name, listed, device, mount, mountReader);
                using var handle = OpenLinuxEntry(parentFd, name);
                var fd = handle.DangerousGetHandle().ToInt32();
                var info = LinuxMetadata(fd);
                if (listed != info || !info.Directory || expectedIdentity is not null && info.Identity != expectedIdentity
                    || mountReader(fd, "") != mount)
                    Changed(root);
                var repositoryRelativeRoot = protectRepositoriesUnder is null
                    ? null : Path.GetRelativePath(protectRepositoriesUnder, full);
                await WalkLinuxAsync(fd, "", entries, budget, deadline.Token, allowLinks, metadataOnly,
                    device, mount, mountReader, refuseEntry, repositoryRelativeRoot,
                    allowRepositoryRoot: full == protectRepositoriesUnder, registration: registration,
                    trackedProjects: trackedProjects);
            }
            return entries.OrderBy(e => e.Path, StringComparer.Ordinal).ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new Refusal("unproven_content", root + " (inventory deadline)"); }
    }

    private static async Task WalkLinuxAsync(int parent, string relative, List<Entry> entries,
        InventoryBudget budget, CancellationToken ct, bool allowLinks, bool metadataOnly, long device, ulong mount,
        Func<int, string, ulong?> readMount, Func<string, bool>? refuseEntry, string? repositoryRelativeRoot,
        bool allowRepositoryRoot = false, bool registration = false, IReadOnlySet<string>? trackedProjects = null)
    {
        var repositoryPath = repositoryRelativeRoot is null ? null : Path.Combine(repositoryRelativeRoot, relative);
        if (repositoryPath is not null)
            RequireNoLinuxGitMetadata(parent, relative.Length == 0 ? "." : relative,
                repositoryPath, allowRepositoryRoot, registration);
        var referenceAssemblies = Path.GetFileName(repositoryPath) == "refs";
        if (referenceAssemblies)
            RequireBuildReferenceDirectory(repositoryPath!, trackedProjects);
        if (relative.Count(c => c == Path.DirectorySeparatorChar) >= 128) throw new Refusal("unproven_content", relative);
        foreach (var child in ListLinuxChildren(parent, ct))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(child); var rel = Path.Combine(relative, name);
            if (refuseEntry?.Invoke(rel) == true)
                throw new Refusal("protected_content", rel);
            // AT_SYMLINK_NOFOLLOW is lstat-equivalent and never opens a FIFO,
            // socket, device or symlink. Record its type as unproven and refuse.
            var listed = LinuxMetadata(parent, name);
            if (repositoryPath is not null)
                RequireNoLinuxGitEntry(Path.Combine(repositoryPath, name), listed, allowRepositoryRoot, registration);
            if (referenceAssemblies)
                RequireReferenceAssembly(rel, listed);
            CheckMount(parent, name, listed, device, mount, readMount);
            // CARD-1677 S2 (opt-in): a symlink is recorded as itself and never opened, so the delete unlinks the link only.
            if (allowLinks && !listed.Directory && !listed.Regular && LinuxIsLink(parent, name))
            {
                budget.Add(listed, rel);
                entries.Add(new(rel, false, metadataOnly ? "link" : null, listed.Identity, listed.Size,
                    metadataOnly ? listed.WriteStamp : null, metadataOnly ? listed.ModifiedUtc : null));
                continue;
            }
            RequireSupported(listed, rel); budget.Add(listed, rel);
            using var handle = OpenLinuxEntry(parent, name);
            var childFd = handle.DangerousGetHandle().ToInt32();
            var opened = LinuxMetadata(childFd);
            if (listed != opened || readMount(childFd, "") != mount) Changed(rel);
            if (referenceAssemblies)
            {
                RequireReferenceAssemblyHeader(handle, rel);
                if (LinuxMetadata(childFd) != opened || LinuxMetadata(parent, name) != listed) Changed(rel);
            }
            var hash = opened.Directory || metadataOnly ? null : await HashAsync(handle, opened, rel, ct);
            entries.Add(new(rel, opened.Directory, hash, opened.Identity, opened.Size,
                metadataOnly ? opened.WriteStamp : null, metadataOnly ? opened.ModifiedUtc : null));
            // Git creates an empty refs directory inside its own linked-worktree
            // registration. Per-worktree refs would be separate custody.
            if (registration && name == "refs")
            {
                if (!opened.Directory || ListLinuxChildren(childFd, ct).Count != 0)
                    throw new Refusal("protected_repository", rel);
            }
            else if (opened.Directory)
                await WalkLinuxAsync(childFd, rel, entries, budget, ct, allowLinks, metadataOnly,
                    device, mount, readMount, refuseEntry, repositoryRelativeRoot, trackedProjects: trackedProjects);
        }
    }

    private static async Task WalkWindowsAsync(string root, string relative, List<Entry> entries,
        InventoryBudget budget, CancellationToken ct)
    {
        if (relative.Count(c => c == Path.DirectorySeparatorChar) >= 128) throw new Refusal("unproven_content", relative);
        foreach (var child in ListChildren(Path.Combine(root, relative), ct))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(root, child);
            RequireWindowsAttributes(child); // metadata only, before any data handle
            using var handle = OpenNoFollow(child);
            var info = WindowsMetadata(handle, child); RequireSupported(info, rel); budget.Add(info, rel);
            var hash = info.Directory ? null : await HashAsync(handle, info, rel, ct);
            entries.Add(new(rel, info.Directory, hash, info.Identity, info.Size));
            if (info.Directory) await WalkWindowsAsync(root, rel, entries, budget, ct);
        }
    }

    internal static async Task ValidateRemainingAsync(string root, IReadOnlyList<Entry> expected, CancellationToken ct,
        bool allowLinks = false, bool metadataOnly = false, Func<int, string, ulong?>? readMount = null,
        Func<string, bool>? refuseEntry = null, string? protectRepositoriesUnder = null, bool registration = false,
        IReadOnlySet<string>? trackedProjects = null)
    {
        var allowed = expected.ToDictionary(e => e.Path, StringComparer.Ordinal);
        foreach (var entry in await InventoryAsync(root, null, ct, allowLinks, metadataOnly, readMount, refuseEntry,
                     protectRepositoriesUnder, registration, trackedProjects))
            if (!allowed.TryGetValue(entry.Path, out var original) || original != entry) Changed(entry.Path);
    }

    private static void RequireSupported(Metadata info, string path)
    {
        if (!info.Directory && !info.Regular) throw new Refusal("unproven_content", path + " (non-regular)");
    }
    private static void Changed(string path) => throw new Refusal("changed_since_inventory", path);
    private static async Task<string> HashAsync(SafeFileHandle handle, Metadata before, string path, CancellationToken ct)
    {
        RequireSupported(before, path);
        if (!before.Regular || before.Size > 268_435_456) throw new Refusal("unproven_content", path + " (file limit)");
        using var borrowed = new SafeFileHandle(handle.DangerousGetHandle(), ownsHandle: false);
        using var stream = new FileStream(borrowed, FileAccess.Read);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024]; long read = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var count = await stream.ReadAsync(buffer, ct);
            if (count == 0) break;
            read += count;
            if (read > before.Size) Changed(path);
            hash.AppendData(buffer, 0, count);
        }
        var after = OperatingSystem.IsWindows() ? WindowsMetadata(handle, path) : LinuxMetadata(handle.DangerousGetHandle().ToInt32());
        if (before != after || read != before.Size) Changed(path);
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    internal static async Task DeleteOwnedAsync(string root, string identity, IReadOnlyList<Entry> entries,
        Action<string>? beforeEntry, Action<string>? afterValidation, CancellationToken ct, bool allowLinks = false,
        bool metadataOnly = false, Func<CancellationToken, Task>? beforeDisposition = null,
        LinuxLeaf? expectedLeaf = null, Func<int, string, ulong?>? readMount = null, Func<string, bool>? refuseEntry = null,
        Func<CancellationToken, Task>? authorizeUnlink = null, Action? confirmBeforeUnlink = null,
        string? protectRepositoriesUnder = null, bool registration = false,
        IReadOnlySet<string>? trackedProjects = null, Action? beforeReferenceAssemblySweep = null)
    {
        if (Identity(root) != identity) Changed(root);
        await ValidateRemainingAsync(root, entries, ct, allowLinks, metadataOnly, readMount, refuseEntry,
            protectRepositoriesUnder, registration, trackedProjects);
        if (beforeDisposition is not null)
            await beforeDisposition(ct);
        var allowed = entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
        if (OperatingSystem.IsWindows())
        {
            using var ancestors = PinWindowsParents(root);
            await DeleteWindowsAsync(root, root, allowed, beforeEntry, identity, afterValidation, ct);
        }
        else
        {
            var full = Path.GetFullPath(root);
            using var parent = OpenLinuxPath(Path.GetDirectoryName(full)!);
            var fd = parent.DangerousGetHandle().ToInt32();
            var name = Path.GetFileName(full);
            var mountReader = readMount ?? TempSweepNative.MountId;
            var parentIdentity = LinuxMetadata(fd);
            var mount = ParentMount(fd, name, mountReader);
            if (expectedLeaf is not null)
            {
                using var leaf = OpenLinuxEntry(fd, name, pathOnly: true);
                if (ReadLinuxLeaf(fd, name, leaf, mountReader) != expectedLeaf) Changed(root);
            }
            void CheckRootParent()
            {
                if (protectRepositoriesUnder is not null)
                    RequireNoLinuxRepositoryAncestors(full, protectRepositoriesUnder, trackedProjects);
                using var namedParent = OpenLinuxPath(Path.GetDirectoryName(full)!);
                var namedFd = namedParent.DangerousGetHandle().ToInt32();
                if (LinuxMetadata(namedFd).Identity != parentIdentity.Identity || mountReader(namedFd, "") != mount)
                    Changed(full);
            }
            var repositoryRelativeRoot = protectRepositoriesUnder is null
                ? null : Path.GetRelativePath(protectRepositoriesUnder, full);
            await DeleteLinuxAsync(fd, name, "", root, allowed, beforeEntry, identity, ct, metadataOnly,
                parentIdentity.Device, mount, mountReader, CheckRootParent, authorizeUnlink, confirmBeforeUnlink,
                strictLinks: expectedLeaf is not null, repositoryRelativeRoot: repositoryRelativeRoot,
                allowRepositoryRoot: full == protectRepositoriesUnder, registration: registration, afterValidation: afterValidation,
                trackedProjects: trackedProjects, beforeReferenceAssemblySweep: beforeReferenceAssemblySweep);
        }
    }

    private static async Task DeleteLinuxAsync(int parent, string name, string relative, string root,
        Dictionary<string, Entry> allowed, Action<string>? beforeEntry, string? rootIdentity, CancellationToken ct,
        bool metadataOnly, long device, ulong mount, Func<int, string, ulong?> readMount, Action checkParent,
        Func<CancellationToken, Task>? authorizeUnlink, Action? confirmBeforeUnlink, bool strictLinks,
        string? repositoryRelativeRoot, bool allowRepositoryRoot = false, bool registration = false,
        bool allowGitPointer = false, bool registrationChild = false, bool referenceAssembly = false,
        Action<string>? afterValidation = null, IReadOnlySet<string>? trackedProjects = null,
        Action? beforeReferenceAssemblySweep = null)
    {
        ct.ThrowIfCancellationRequested();
        if (relative.Length != 0 && !allowed.ContainsKey(relative)) Changed(relative);
        beforeEntry?.Invoke(Path.Combine(root, relative));
        checkParent();
        var listed = LinuxMetadata(parent, name);
        var repositoryPath = repositoryRelativeRoot is null ? null : Path.Combine(repositoryRelativeRoot, relative);
        if (repositoryPath is not null && relative.Length != 0)
            RequireNoLinuxGitEntry(repositoryPath, listed, allowGitPointer, registrationChild);
        if (referenceAssembly)
            RequireReferenceAssembly(relative, listed);
        CheckMount(parent, name, listed, device, mount, readMount);
        // Preserve the existing late-link contract: unlink only the link itself.
        // No other non-regular replacement may be read or deleted.
        if (!listed.Directory && !listed.Regular)
        {
            if (relative.Length != 0 && LinuxIsLink(parent, name))
            {
                // CARD-1677 S2: a link the inventory recorded must still be that very link.
                var recorded = allowed[relative];
                if (strictLinks && recorded.Identity != listed.Identity
                    || metadataOnly && (recorded.Hash != "link" || recorded.Identity != listed.Identity || recorded.WriteStamp != listed.WriteStamp)
                    || !metadataOnly && !recorded.Directory && recorded.Hash is null && recorded.Identity != listed.Identity)
                    Changed(relative);
                if (authorizeUnlink is not null)
                    await authorizeUnlink(ct);
                ct.ThrowIfCancellationRequested();
                confirmBeforeUnlink?.Invoke();
                checkParent();
                if (LinuxMetadata(parent, name) != listed) Changed(relative);
                CheckMount(parent, name, listed, device, mount, readMount);
                UnlinkLinux(parent, name, directory: false);
                return;
            }
            throw new Refusal("unproven_content", relative + " (non-regular)");
        }
        using var handle = OpenLinuxEntry(parent, name);
        var info = LinuxMetadata(handle.DangerousGetHandle().ToInt32());
        if (listed != info || readMount(handle.DangerousGetHandle().ToInt32(), "") != mount) Changed(relative);
        if (relative.Length == 0)
        {
            if (!info.Directory || info.Identity != rootIdentity) Changed(root);
        }
        else
        {
            var entry = allowed[relative];
            if (entry.Identity != info.Identity || entry.Directory != info.Directory || entry.Size != info.Size) Changed(relative);
            if (metadataOnly && (entry.Hash == "link" || entry.WriteStamp != info.WriteStamp)) Changed(relative);
            if (!metadataOnly && info.Regular && await HashAsync(handle, info, relative, ct) != entry.Hash) Changed(relative);
        }
        if (info.Directory)
        {
            var childFd = handle.DangerousGetHandle().ToInt32();
            void CheckDirectory()
            {
                checkParent();
                var currentDirectory = LinuxMetadata(parent, name);
                if (currentDirectory.Identity != info.Identity || !currentDirectory.Directory) Changed(relative);
                CheckMount(parent, name, currentDirectory, device, mount, readMount);
                if (repositoryPath is not null)
                    RequireNoLinuxGitMetadata(childFd, Path.Combine(root, relative), repositoryPath,
                        allowRepositoryRoot, registration);
            }
            if (repositoryPath is not null)
                CheckDirectory();
            var children = ListLinuxChildren(childFd, ct);
            if (registrationChild && name == "refs" && children.Count != 0)
                throw new Refusal("protected_repository", relative);
            var referenceAssemblies = Path.GetFileName(repositoryPath) == "refs";
            if (referenceAssemblies && !registrationChild)
            {
                RequireBuildReferenceDirectory(repositoryPath!, trackedProjects);
                if (children.Count > 0)
                    beforeReferenceAssemblySweep?.Invoke();
            }
            // Keep the slot's own gitdir pointer until the rest of the worktree is disposed.
            if (allowRepositoryRoot)
                children = children.OrderBy(child => Path.GetFileName(child) == ".git").ToArray();
            // Keep the checkpoint's artifacts directory while disposing its top-level refs.
            else if (IsCheckpointOutput(Path.GetFileName(repositoryPath)))
                children = children.OrderBy(child => Path.GetFileName(child) != "refs").ToArray();
            foreach (var child in children)
            {
                var childName = Path.GetFileName(child);
                await DeleteLinuxAsync(childFd, childName, Path.Combine(relative, childName),
                    root, allowed, beforeEntry, null, ct, metadataOnly, device, mount, readMount, CheckDirectory,
                    authorizeUnlink, confirmBeforeUnlink, strictLinks, repositoryRelativeRoot,
                    allowGitPointer: allowRepositoryRoot, registrationChild: registration,
                    referenceAssembly: referenceAssemblies, afterValidation: afterValidation,
                    trackedProjects: trackedProjects, beforeReferenceAssemblySweep: beforeReferenceAssemblySweep);
            }
        }
        ct.ThrowIfCancellationRequested();
        if (authorizeUnlink is not null)
            await authorizeUnlink(ct);
        ct.ThrowIfCancellationRequested();
        confirmBeforeUnlink?.Invoke();
        if (referenceAssembly)
            RequireReferenceAssemblyHeader(handle, relative);
        checkParent();
        if (info.Directory && repositoryPath is not null)
            RequireNoLinuxGitMetadata(handle.DangerousGetHandle().ToInt32(), Path.Combine(root, relative),
                repositoryPath, allowRepositoryRoot, registration);
        using var referenceLeaf = referenceAssembly ? OpenLinuxEntry(parent, name, pathOnly: true) : null;
        if (referenceLeaf is not null)
        {
            var leafFd = referenceLeaf.DangerousGetHandle().ToInt32();
            if (LinuxMetadata(leafFd) != info || readMount(leafFd, "") != mount) Changed(relative);
        }
        var current = LinuxMetadata(handle.DangerousGetHandle().ToInt32());
        var named = LinuxMetadata(parent, name);
        CheckMount(parent, name, named, device, mount, readMount);
        if ((!info.Directory && current != info) || named != current) Changed(relative);
        if (referenceAssembly)
        {
            afterValidation?.Invoke(Path.Combine(root, relative));
            if (LinuxMetadata(parent, name) != current) Changed(relative);
        }
        // The unleased slot and holder scan limit who can race the refs sweep. A process in
        // the runner container can still rename a leaf after this check: unlinkat uses a name.
        UnlinkLinux(parent, name, info.Directory);
    }

    private static SafeFileHandle OpenLinuxEntry(int parent, string name, bool pathOnly = false)
    {
        var raw = openat(parent, name, 0x20000 | 0x80000 | (pathOnly ? 0x200000 : 0x800));
        if (raw < 0) throw Failure("open", name);
        return new SafeFileHandle((IntPtr)raw, ownsHandle: true);
    }

    private static SafeFileHandle OpenLinuxPath(string path)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException("S5 descriptor layout is qualified for Linux x64; Windows uses handles");
        var current = new SafeFileHandle((IntPtr)openat(-100, "/", 0x10000 | 0x20000 | 0x80000), true);
        if (current.IsInvalid) throw Failure("open", path);
        try
        {
            foreach (var component in Path.GetFullPath(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                var next = openat(current.DangerousGetHandle().ToInt32(), component, 0x10000 | 0x20000 | 0x80000);
                if (next < 0) throw Failure("open", path);
                current.Dispose(); current = new SafeFileHandle((IntPtr)next, true);
            }
            return current;
        }
        catch { current.Dispose(); throw; }
    }

    private static Metadata LinuxMetadata(int fd, string? name = null, bool directStore = false)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (LinuxStat(fd, name, buffer, directStore) != 0) throw Failure("stat", name ?? "owned descriptor");
            var mode = Marshal.ReadInt32(buffer, 24) & 0xf000;
            var directory = mode == 0x4000; var regular = mode == 0x8000;
            var device = Marshal.ReadInt64(buffer, 0);
            return new($"{device:x}:{Marshal.ReadInt64(buffer, 8):x}", directory, regular,
                regular ? Marshal.ReadInt64(buffer, 48) : 0,
                $"{Marshal.ReadInt64(buffer, 88):x}:{Marshal.ReadInt64(buffer, 96):x}:{Marshal.ReadInt64(buffer, 104):x}:{Marshal.ReadInt64(buffer, 112):x}",
                DateTimeOffset.FromUnixTimeSeconds(Marshal.ReadInt64(buffer, 88)).UtcDateTime.AddTicks(Marshal.ReadInt64(buffer, 96) / 100),
                mode, device);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static int LinuxStat(int fd, string? name, IntPtr buffer, bool directStore)
    {
        const int noFollow = 0x100;
        try { return name is null ? fstat(fd, buffer) : fstatat(fd, name, buffer, noFollow); }
        catch (EntryPointNotFoundException) when (directStore)
        {
            // Before glibc 2.33 the public stat macros used the versioned x64 entry points.
            const int statVersion = 1;
            try { return name is null ? __fxstat(statVersion, fd, buffer) : __fxstatat(statVersion, fd, name, buffer, noFollow); }
            catch (EntryPointNotFoundException ex) { throw new IOException("Direct store filesystem metadata is unavailable.", ex); }
        }
    }

    private static bool LinuxIsLink(int parent, string name)
    {
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            if (fstatat(parent, name, buffer, 0x100) != 0) throw Failure("stat", name);
            return (Marshal.ReadInt32(buffer, 24) & 0xf000) == 0xa000;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    [DllImport("libc", SetLastError = true)] private static extern int openat(int fd, string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int unlinkat(int fd, string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int fstat(int fd, IntPtr stat);
    [DllImport("libc", SetLastError = true)] private static extern int fstatat(int fd, string path, IntPtr stat, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int __fxstat(int version, int fd, IntPtr stat);
    [DllImport("libc", SetLastError = true)] private static extern int __fxstatat(int version, int fd, string path, IntPtr stat, int flags);

    private static async Task DeleteWindowsAsync(string path, string root, Dictionary<string, Entry> allowed,
        Action<string>? beforeEntry, string? rootIdentity, Action<string>? afterValidation, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var relative = Path.GetRelativePath(root, path);
        if (relative != "." && !allowed.ContainsKey(relative)) Changed(relative);
        beforeEntry?.Invoke(path);
        using var handle = OpenNoFollow(path, deleting: true);
        if (!GetFileInformationByHandle(handle, out var raw)) throw Failure("inspect", path);
        if ((raw.FileAttributes & 0x400) != 0)
        {
            if (relative == ".") Changed(path);
            MarkDeleted(handle, path); // disposition of the reparse entry itself
            return;
        }
        var info = WindowsMetadata(handle, path); RequireSupported(info, path);
        if (relative == ".")
        {
            if (!info.Directory || info.Identity != rootIdentity) Changed(path);
        }
        else
        {
            var entry = allowed[relative];
            if (entry.Identity != info.Identity || entry.Directory != info.Directory || entry.Size != info.Size) Changed(relative);
            if (info.Regular && await HashAsync(handle, info, path, ct) != entry.Hash) Changed(relative);
        }
        afterValidation?.Invoke(path);
        if (info.Directory)
            foreach (var child in ListChildren(path, ct))
                await DeleteWindowsAsync(child, root, allowed, beforeEntry, null, afterValidation, ct);
        ct.ThrowIfCancellationRequested();
        // This very handle denies write and delete sharing until disposition;
        // ancestor handles likewise prevent replacement of the traversed chain.
        MarkDeleted(handle, path);
    }

    private static Metadata WindowsMetadata(SafeFileHandle handle, string path)
    {
        if (!GetFileInformationByHandle(handle, out var info)) throw Failure("inspect", path);
        if ((info.FileAttributes & (0x400 | 0x40)) != 0 || GetFileType(handle) != 1)
            throw new Refusal("unproven_content", path + " (non-regular/reparse)");
        var directory = (info.FileAttributes & 0x10) != 0;
        return new($"{info.VolumeSerialNumber:x}:{info.FileIndexHigh:x}:{info.FileIndexLow:x}", directory, !directory,
            directory ? 0 : ((long)info.FileSizeHigh << 32) | info.FileSizeLow,
            $"{info.LastWriteTimeHigh:x}:{info.LastWriteTimeLow:x}");
    }
    private static void RequireWindowsAttributes(string path)
    {
        if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
            throw new Refusal("unproven_content", path + " (non-regular/reparse)");
    }
    private sealed class WindowsParents : IDisposable
    {
        internal List<SafeFileHandle> Handles { get; } = [];
        public void Dispose() { foreach (var handle in Handles.AsEnumerable().Reverse()) handle.Dispose(); }
    }
    private static WindowsParents PinWindowsParents(string path)
    {
        var parents = new WindowsParents();
        try
        {
            var full = Path.GetFullPath(path); var current = Path.GetPathRoot(full)!;
            var components = full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < components.Length; i++)
            {
                var handle = OpenNoFollow(current, pinOnly: true); parents.Handles.Add(handle);
                if (!WindowsMetadata(handle, current).Directory) Changed(current);
                current = Path.Combine(current, components[i]);
            }
            return parents;
        }
        catch { parents.Dispose(); throw; }
    }

    private static SafeFileHandle OpenNoFollow(string path, bool deleting = false, bool pinOnly = false)
    {
        // GENERIC_READ plus DELETE only for disposition. Share READ only:
        // concurrent write/delete/rename cannot race validation and disposition.
        // Existing conflicting writers cause a bounded refusal, never a bypass.
        for (var attempt = 1; ; attempt++)
        {
            var handle = CreateFileW(path, (pinOnly ? 0x80u : 0x80000000u) | (deleting ? 0x10000u : 0u), pinOnly ? 0x3u : 0x1u,
                IntPtr.Zero, 3, 0x00200000 | 0x02000000, IntPtr.Zero);
            if (!handle.IsInvalid) return handle;
            var error = Marshal.GetLastPInvokeError(); handle.Dispose();
            if (error != 32 || attempt == 5) throw Failure("open", path, error);
            Thread.Sleep(100);
        }
    }

    private static IReadOnlyList<string> ListLinuxChildren(int fd, CancellationToken ct)
    {
        // Reading the directory stream needs read access. Looking up "." through
        // the descriptor also proves search access, even when the stream is empty.
        _ = LinuxMetadata(fd, ".");
        return ListChildren("/proc/self/fd/" + fd, ct);
    }

    private static IReadOnlyList<string> ListChildren(string path, CancellationToken ct)
    {
        var children = new List<string>();
        foreach (var child in Directory.EnumerateFileSystemEntries(path, "*", ListOnly))
        {
            ct.ThrowIfCancellationRequested();
            // .NET directory enumeration uses replacement decoding on Unix. Refuse the ambiguous
            // name before it can be re-encoded for a descriptor-relative filesystem operation.
            if (OperatingSystem.IsLinux() && Path.GetFileName(child).Contains('\uFFFD'))
                throw new Refusal("unproven_content", path + " (ambiguous filename)");
            if (children.Count >= 100_000) throw new Refusal("unproven_content", path + " (entry limit)");
            children.Add(child);
        }
        children.Sort(StringComparer.Ordinal); return children;
    }

    private static void MarkDeleted(SafeFileHandle handle, string path)
    {
        // FILE_DISPOSITION_DELETE | POSIX_SEMANTICS | IGNORE_READONLY_ATTRIBUTE: the name goes at once
        // so the parent can follow, and a read-only file goes as Git would remove it.
        var ex = new FileDispositionInfoEx { Flags = 0x1 | 0x2 | 0x10 };
        if (SetFileInformationByHandle(handle, 21, ref ex, (uint)Marshal.SizeOf<FileDispositionInfoEx>())) return;
        var error = Marshal.GetLastPInvokeError();
        // Volumes without the extended disposition (FAT, some network shares) take the classic one.
        if (error is not (87 or 1 or 50)) throw Failure("delete", path, error);
        var classic = new FileDispositionInfo { DeleteFile = 1 };
        if (!SetFileInformationByHandle(handle, 4, ref classic, (uint)Marshal.SizeOf<FileDispositionInfo>()))
            throw Failure("delete", path);
    }

    private static EnumerationOptions ListOnly => new()
    {
        RecurseSubdirectories = false, AttributesToSkip = 0, IgnoreInaccessible = false, ReturnSpecialDirectories = false,
    };

    private static IOException Failure(string step, string path, int? error = null)
    {
        var code = error ?? Marshal.GetLastPInvokeError();
        return new IOException($"no_follow_{step}_failed: {path}: {new Win32Exception(code).Message}", code);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfoEx { public uint Flags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDispositionInfo { public byte DeleteFile; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint FileAttributes, CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh,
            LastWriteTimeLow, LastWriteTimeHigh, VolumeSerialNumber, FileSizeHigh, FileSizeLow,
            NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr securityAttributes, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass,
        ref FileDispositionInfoEx info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int infoClass,
        ref FileDispositionInfo info, uint size);
}
