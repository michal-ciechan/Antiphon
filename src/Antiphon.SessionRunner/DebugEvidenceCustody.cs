using System.Text.Json;
using System.Text.RegularExpressions;
using Antiphon.SessionRunner.Contracts;
using static Antiphon.SessionRunner.RunnerWorkspaceNoFollowDelete;

namespace Antiphon.SessionRunner;

/// <summary>Managed writer, reader, and sweep custody over the same stable Linux lock inode.</summary>
internal sealed class DebugEvidenceCustody(string root, string locks, int uid)
{
    internal const string Marker = ".antiphon-debug-evidence-owner";
    internal const string ProductionRoot = "/work/debug-evidence";
    internal const string LockDirectoryName = ".antiphon-debug-evidence-locks";
    private static readonly Regex NamePattern = new(@"^task-[0-9a-f]{8}\z", RegexOptions.CultureInvariant);
    private sealed record Registration(int Version, Guid TaskId, string Identity);

    internal string Root => root;

    internal static DebugEvidenceCustody Production() =>
        new(ProductionRoot, "/work/" + LockDirectoryName, TempSweepNative.EffectiveUid());

    internal static string Name(Guid taskId) => "task-" + taskId.ToString("N")[..8];

    internal static bool RegisteredName(string name) => NamePattern.IsMatch(name);

    internal LinuxLeaf VerifyRoot(Func<int, string, ulong?>? readMount = null)
    {
        if (Path.GetFullPath(root) != root)
            throw new Refusal("outside_scope", root);
        var proof = ReadLinuxLeaf(root, readMount);
        if (proof.Kind != 0x4000 || TempSweepNative.LstatUid(root) != uid)
            throw new Refusal("outside_scope", root);
        return proof;
    }

    internal DebugEvidenceLease Acquire(string name, bool exclusive, bool create = false)
    {
        if (!RegisteredName(name))
            throw new Refusal("debug_name_unregistered", name);
        return AcquireDebugEvidenceLease(locks, name, (uint)uid, exclusive, create);
    }

    internal Guid ReadOwner(string path, LinuxLeaf leaf)
    {
        if (Path.GetFullPath(path) != path || Path.GetDirectoryName(path) != root
            || leaf.Kind != 0x4000 || !RegisteredName(Path.GetFileName(path)))
            throw new Refusal("outside_scope", path);
        try
        {
            var bytes = ReadDebugMarker(path, leaf, Marker, (uint)uid, limit: 512);
            var marker = JsonSerializer.Deserialize<Registration>(bytes, PhoneHomeFraming.Json);
            if (marker is { Version: 1 } && marker.TaskId != Guid.Empty && marker.Identity == leaf.Identity
                && Name(marker.TaskId) == Path.GetFileName(path))
                return marker.TaskId;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            throw new Refusal("debug_marker_unproven", path);
        }
        throw new Refusal("debug_marker_unproven", path);
    }

    internal async Task UseAsync(Guid taskId, bool create, Func<string, string, DebugEvidenceLease, Task> use)
    {
        if (taskId == Guid.Empty)
            throw new ArgumentException("A full, nonempty Debug task ID is required.", nameof(taskId));

        var name = Name(taskId);
        using var lease = Acquire(name, exclusive: false, create: create);
        if (create)
            TryCreateEvidenceDirectory(root);
        var parent = VerifyRoot();
        var path = Path.Combine(root, name);
        if (create && TryCreateEvidenceDirectory(path))
        {
            var created = ReadLinuxLeaf(path);
            var registration = new Registration(1, taskId, created.Identity);
            WriteDebugMarker(path, created, Marker, (uint)uid, JsonSerializer.SerializeToUtf8Bytes(registration, PhoneHomeFraming.Json));
        }

        var leaf = ReadLinuxLeaf(path);
        if (leaf.ParentIdentity != parent.Identity || ReadOwner(path, leaf) != taskId)
            throw new Refusal("debug_marker_unproven", path);
        lease.Verify();
        await use(path, leaf.Identity, lease);
    }

    internal static async Task<int> RunCommandAsync(string[] args)
    {
        if (!OperatingSystem.IsLinux() || args is not [_, "write" or "read", var id, "--", _, ..]
            || !Guid.TryParse(id, out var taskId) || taskId == Guid.Empty)
        {
            Console.Error.WriteLine("Usage (Linux): Antiphon.SessionRunner debug-evidence write|read <full-task-id> -- <command> [arguments]");
            return 2;
        }
        try
        {
            await Production().UseAsync(taskId, args[1] == "write", (path, identity, lease) =>
            {
                lease.Exec(path, identity, args[4..]);
                return Task.CompletedTask;
            });
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }
}
