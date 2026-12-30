using System.Diagnostics;
using System.Runtime.InteropServices;
using Antiphon.Server.Infrastructure.Git;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>The no-follow delete that Linux and macOS share. Its races are in <see cref="WorktreeNoFollowDeleteTests"/>.</summary>
[Category("Integration")]
public class WorktreeNoFollowDeleteUnixTests
{
    [DllImport("libc", SetLastError = true)]
    private static extern int chflags(string path, uint flags);

    /// <summary>The identity names the directory itself, and no link on the way to it is followed.</summary>
    [Test]
    public async Task The_identity_is_the_inode_and_changes_with_the_directory()
    {
        using var tree = new Scratch();
        var path = tree.Folder("a/tree");
        var identity = WorktreeNoFollowDelete.DirectoryIdentity(path);
        tree.File("a/tree/child", "x");
        WorktreeNoFollowDelete.DirectoryIdentity(path).ShouldBe(identity);
        Directory.Move(path, path + "-moved");
        WorktreeNoFollowDelete.DirectoryIdentity(path + "-moved").ShouldBe(identity);
        Directory.CreateDirectory(path);
        WorktreeNoFollowDelete.DirectoryIdentity(path).ShouldNotBe(identity);
        if (OperatingSystem.IsWindows()) return;

        using var stat = Process.Start(new ProcessStartInfo("stat",
            OperatingSystem.IsMacOS() ? ["-f", "%i:%FB", path + "-moved"] : ["-c", "%i", path + "-moved"])
            { RedirectStandardOutput = true })!;
        // The birth time tells a new directory from the recorded one if the file system gives out the same inode again.
        var parts = identity.Split(':');
        (OperatingSystem.IsMacOS() ? string.Join(':', parts[3..]) : parts[3])
            .ShouldBe((await stat.StandardOutput.ReadToEndAsync()).Trim());
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "link"), Path.Combine(tree.Root, "a"));
        Should.Throw<IOException>(() => WorktreeNoFollowDelete.DirectoryIdentity(Path.Combine(tree.Root, "link", "tree")));
    }

    /// <summary>macOS gives temporary paths as /var/... or /tmp/..., and both are links into /private.</summary>
    [Test]
    public void A_path_through_the_systems_own_links_is_accepted()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var root = Directory.CreateDirectory("/tmp/no-follow-" + Guid.NewGuid().ToString("N")).FullName;
        try
        {
            var tree = Directory.CreateDirectory(Path.Combine(root, "tree")).FullName;
            File.WriteAllText(Path.Combine(tree, "a.txt"), "a");
            tree.ShouldStartWith("/tmp/");

            WorktreeNoFollowDelete.DirectoryIdentity(tree).ShouldBe(WorktreeNoFollowDelete.DirectoryIdentity("/private" + tree));
            WorktreeNoFollowDelete.Delete(tree);
            Directory.Exists(tree).ShouldBeFalse();
        }
        finally { Directory.Delete(root, recursive: true); }
        WorktreeNoFollowDelete.DirectoryIdentity("/var/tmp").ShouldBe(WorktreeNoFollowDelete.DirectoryIdentity("/private/var/tmp"));
    }

    [Test]
    public void A_link_is_deleted_and_never_read_or_followed()
    {
        // File links need a privilege there.
        if (OperatingSystem.IsWindows()) return;
        using var tree = new Scratch();
        var kept = tree.File("outside/kept.txt", "precious");
        tree.File("tree/own.txt", "disposable");
        var file = Path.Combine(tree.Root, "tree", "file-link");
        File.CreateSymbolicLink(file, kept);
        Directory.CreateSymbolicLink(Path.Combine(tree.Root, "tree", "folder-link"), Path.Combine(tree.Root, "outside"));

        WorktreeNoFollowDelete.RegularFileHash(file).ShouldBe("");
        WorktreeNoFollowDelete.GitBlobSha1(file).ShouldBe("");
        WorktreeNoFollowDelete.ReadReceipt(file).ShouldBe(new WorktreeNoFollowDelete.ReceiptDigest("", ""));
        WorktreeNoFollowDelete.Delete(Path.Combine(tree.Root, "tree"), preserveNestedRepositories: true);

        Directory.Exists(Path.Combine(tree.Root, "tree")).ShouldBeFalse();
        File.ReadAllText(kept).ShouldBe("precious");
    }

    /// <summary>The name is given to another file after it was listed and before it is hashed.</summary>
    [Test]
    [Arguments("file")]
    [Arguments("link")]
    public void A_file_replaced_before_its_hash_is_kept(string replacement)
    {
        // It holds the file by a handle that shares no delete.
        if (OperatingSystem.IsWindows()) return;
        using var tree = new Scratch();
        var path = tree.File("tree/file.txt", "approved");
        var other = tree.File("other.txt", "approved");
        var approval = Approve(Path.Combine(tree.Root, "tree"));
        var hashes = 0;
        var error = Should.Throw<ApprovedTreeRejectedException>(() => Under(approval, () =>
            WorktreeNoFollowDelete.Delete(Path.Combine(tree.Root, "tree"), preserveNestedRepositories: true), read =>
        {
            // The delete names the file relative to the folder it holds; the census before it reads the whole path.
            if (read != "file.txt" || hashes++ != 0) return;
            if (replacement == "file") File.Move(other, path, overwrite: true);
            else { File.Delete(path); File.CreateSymbolicLink(path, other); }
        }));

        hashes.ShouldBeGreaterThan(0);
        error.Reason.ShouldBe("set_aside_content_changed");
        File.ReadAllText(path).ShouldBe("approved", "the same bytes in another file are still another file");
    }

    /// <summary>APFS finds a name in any case and any Unicode form, and keeps the one it was created with.</summary>
    [Test]
    public void Names_outside_ascii_are_deleted_as_they_are_stored()
    {
        using var tree = new Scratch();
        string[] names = ["\u00c4rger.txt", "e\u0301te\u0301/\u65e5\u672c\u8a9e.txt", "ReadMe.TXT", "\U0001F600/a b.txt"];
        var kept = tree.File("outside/\u00c4rger.txt", "precious");
        foreach (var name in names) tree.File("tree/" + name, name);
        var root = Path.Combine(tree.Root, "tree");
        var approval = Approve(root);

        // The receipt speaks of another spelling: refused before the first name goes.
        foreach (var (stored, other) in new[] { ("\u00c4rger.txt", "A\u0308rger.txt"), ("ReadMe.TXT", "readme.txt") })
        {
            var differs = new RemovalApproval.Listing
            {
                Names = [.. approval.Names.Select(n => n == stored ? other : n)], Kinds = approval.Kinds, Hashes = approval.Hashes,
            };
            Should.Throw<ApprovedTreeRejectedException>(() => Under(differs, () => WorktreeNoFollowDelete.Delete(root)));
            foreach (var name in names) File.Exists(Path.Combine(root, name)).ShouldBeTrue(name);
        }

        Under(approval, () => WorktreeNoFollowDelete.Delete(root, preserveNestedRepositories: true));

        Directory.Exists(root).ShouldBeFalse();
        File.ReadAllText(kept).ShouldBe("precious");
    }

    /// <summary>The owner's lock flag of macOS. Linux needs root for its own, and Windows holds an entry by a handle.</summary>
    [Test]
    [Arguments("tree/z/locked.txt")]
    [Arguments("tree/z")]
    [Arguments("tree/.git")]
    public void A_locked_entry_keeps_the_whole_tree(string locked)
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var tree = new Scratch();
        string[] files = [tree.File("tree/a.txt", "a"), tree.File("tree/z/locked.txt", "b"), tree.File("tree/.git", "gitdir: x")];
        var root = Path.Combine(tree.Root, "tree");
        var target = Path.Combine(tree.Root, locked);
        chflags(target, 2).ShouldBe(0);
        try
        {
            foreach (var act in new Action[]
            {
                () => WorktreeNoFollowDelete.MoveAside(root, root + "-aside"),
                () => WorktreeNoFollowDelete.Delete(root),
            })
                Should.Throw<IOException>(act).Message.ShouldBe("no_follow_immutable: " + target);
            files.ShouldAllBe(file => File.Exists(file));
        }
        finally
        {
            chflags(target, 0);
            // Where a failed test may have left it.
            chflags(root + "-aside" + target[root.Length..], 0);
        }

        WorktreeNoFollowDelete.Delete(root);
        Directory.Exists(root).ShouldBeFalse();
    }

    /// <summary>A volume, another folder of the same volume, or a single file, mounted in the tree or as the tree.</summary>
    [Test]
    [Arguments("volume", "tree/m/z v\\040\u00e4")]
    [Arguments("folder", "tree/m/z v\\040\u00e4")]
    [Arguments("file", "tree/m/z v\\040\u00e4")]
    [Arguments("volume", "tree")]
    [Arguments("folder", "tree")]
    public void A_mount_in_the_tree_keeps_the_whole_tree(string kind, string place)
    {
        using var tree = new Scratch();
        var root = tree.Folder("tree");
        var target = Path.Combine(tree.Root, place);
        using var mount = TestMount.AttachOrSkip(tree.Root, kind, target);
        string[] files = [mount.Kept, tree.File("tree/a.txt", "a"), tree.File("tree/z/b.txt", "b")];

        try { WorktreeNoFollowDelete.MoveAside(root, root + "-aside"); }
        catch (IOException refused) { refused.Message.ShouldBe("no_follow_mount: " + target); }
        // macOS detaches a volume only at the place it was mounted.
        if (WorktreeNoFollowDelete.Restore(root + "-aside", root)) Assert.Fail("The tree was moved with the mount in it.");
        Should.Throw<IOException>(() => WorktreeNoFollowDelete.Delete(root)).Message.ShouldBe("no_follow_mount: " + target);
        files.ShouldAllBe(file => File.Exists(file));

        mount.Detach();
        WorktreeNoFollowDelete.Delete(root);
        Directory.Exists(root).ShouldBeFalse();
    }

    /// <summary>The mount appears once the delete has begun, and holds the very names and bytes the receipt approved.</summary>
    [Test]
    [Arguments("volume")]
    [Arguments("folder")]
    public void A_folder_mounted_during_the_delete_is_not_entered(string kind)
    {
        using var tree = new Scratch();
        // The order of a listing is not defined: the mount goes on the folder that is still to come.
        foreach (var name in new[] { "p", "q" }) tree.File("tree/" + name + "/" + name + ".txt", "same");
        var root = Path.Combine(tree.Root, "tree");
        TestMount.AttachOrSkip(tree.Root, kind, tree.Folder("probe")).Detach();
        TestMount? late = null;
        try
        {
            var error = Should.Throw<IOException>(() => Under(Approve(root), () => WorktreeNoFollowDelete.Delete(root), read =>
            {
                // The delete names the file relative to the folder it holds; the census before it reads the whole path.
                if (late is not null || read is not ("p.txt" or "q.txt")) return;
                var other = read == "p.txt" ? "q" : "p";
                late = TestMount.AttachOrSkip(tree.Root, kind, Path.Combine(root, other), other + ".txt");
            }));

            error.Message.ShouldBe("no_follow_mount: " + late!.Target);
            File.ReadAllText(late.Kept).ShouldBe("same");
        }
        finally { late?.Dispose(); }
    }

    /// <summary>The check before the move, against mounts every host has. It only reads.</summary>
    [Test]
    public void The_systems_own_mounts_are_found()
    {
        // A volume mounted in a folder is a reparse point there, and goes as the link.
        if (OperatingSystem.IsWindows()) return;
        Should.Throw<IOException>(() => WorktreeNoFollowDelete.RejectUndeletable("/dev")).Message.ShouldStartWith("no_follow_mount: /dev");
    }

    private static void Under(RemovalApproval.Listing approval, Action act, Action<string>? reading = null)
    {
        RemovalApproval.Current.Value = approval;
        WorktreeNoFollowDelete.Tally.Value = reading is null ? null : new() { Reading = reading };
        try { act(); }
        finally { (RemovalApproval.Current.Value, WorktreeNoFollowDelete.Tally.Value) = (null, null); }
    }

    private sealed class Scratch : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("no-follow-").FullName;

        public string Folder(string relative) => Directory.CreateDirectory(Path.Combine(Root, relative)).FullName;

        public string File(string relative, string text)
        {
            var path = Path.Combine(Root, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            System.IO.File.WriteAllText(path, text);
            return path;
        }

        public void Dispose() => Directory.Delete(Root, recursive: true);
    }

    private static RemovalApproval.Listing Approve(string tree)
    {
        var entries = WorktreeNoFollowDelete.Walk(tree).ToList();
        return new()
        {
            Names = [.. entries.Select(e => e.Relative)],
            Kinds = entries.ToDictionary(e => e.Relative, e => e.Kind!),
            Hashes = entries.Where(e => e.Kind == "file")
                .ToDictionary(e => e.Relative, e => WorktreeNoFollowDelete.RegularFileHash(e.Path)!),
        };
    }
}
