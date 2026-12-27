using Antiphon.Server.Infrastructure.Git;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Infrastructure;

/// <summary>Guarded removal's tree walks take each entry's kind from its directory's listing, not from a read per path.</summary>
[Category("Integration")]
public sealed class WorktreeTreeListingTests
{
    [Test]
    public void The_census_reads_one_path_per_directory_and_still_finds_every_repository()
    {
        using var tree = new Tree();
        tree.Write(".git", "gitdir: elsewhere");
        for (var i = 0; i < 40; i++) tree.Write($"bin/out/f{i}.dll", "built");
        tree.Write("a/linked/.git", "gitdir: private");
        tree.Write("a/clone/.git/config", "private");
        tree.Write("b/damaged/head", "ref: refs/heads/x");
        tree.Write("b/bare/HEAD", "ref: refs/heads/x");
        tree.Directory("b/bare/objects");
        tree.Directory("b/bare/refs");

        var tally = Tallied(() =>
        {
            WorktreeNestedRepositories.Find(tree.Root, bareOnly: false, out var linked)
                .ShouldBe(["a/clone/", "a/linked/", "b/bare/", "b/damaged/"]);
            linked.ShouldBeFalse();
        });

        // The root, bin, bin/out, a, b and the four repositories.
        tally.PathReads.ShouldBe(9);
        WorktreeNestedRepositories.Find(tree.Root, bareOnly: true).ShouldBe(["b/bare/"]);
    }

    [Test]
    public void The_census_reports_a_link_and_never_enters_it()
    {
        using var outside = new Tree();
        outside.Write("private/HEAD", "ref: refs/heads/x");
        using var tree = new Tree();
        tree.Write("obj/a.txt", "built");
        WorktreeNestedRepositories.Find(tree.Root, bareOnly: false, out var before).ShouldBeEmpty();
        before.ShouldBeFalse();

        using var link = DirectoryLink.TryCreate(Path.Combine(tree.Root, "obj", "out"), outside.Root);
        if (link is null) { Skip.Test("This host cannot create a directory junction or symbolic link."); return; }
        WorktreeNestedRepositories.Find(tree.Root, bareOnly: false, out var after).ShouldBeEmpty();
        after.ShouldBeTrue();
    }

    [Test]
    public void A_folder_swapped_for_a_link_after_it_was_listed_is_reported()
    {
        using var outside = new Tree();
        outside.Write("private/HEAD", "ref: refs/heads/x");
        using var tree = new Tree();
        tree.Directory("obj");
        var obj = Path.Combine(tree.Root, "obj");
        DirectoryLink? link = null;
        try
        {
            var linked = false;
            Tallied(() => WorktreeNestedRepositories.Find(tree.Root, bareOnly: false, out linked).ShouldBeEmpty(), path =>
            {
                // The census asks for obj itself only once its parent has been listed.
                if (path != obj || link is not null) return;
                System.IO.Directory.Delete(obj);
                link = DirectoryLink.TryCreate(obj, outside.Root);
            });
            if (link is null) { Skip.Test("This host cannot create a directory junction or symbolic link."); return; }
            linked.ShouldBeTrue();
        }
        finally { link?.Dispose(); }
    }

    [Test]
    public void Another_case_of_the_git_entry_marks_a_repository_where_the_volume_answers_it()
    {
        using var tree = new Tree();
        tree.Write("a/.GIT", "gitdir: private");

        WorktreeNestedRepositories.Find(tree.Root, bareOnly: false)
            .ShouldBe(File.Exists(Path.Combine(tree.Root, "a", ".git")) ? ["a/"] : []);
    }

    [Test]
    public void The_listing_gives_the_kinds_and_lengths_a_read_per_path_gives()
    {
        using var outside = new Tree();
        outside.Write("private.txt", "outside");
        using var tree = new Tree();
        tree.Write(".git", "gitdir: elsewhere");
        tree.Write("keep.txt", "seven b");
        tree.Write("sub/.git", "gitdir: private");
        tree.Write("sub/deep/empty.txt", "");
        tree.Directory("sub/none");
        File.SetAttributes(tree.Write("sub/readonly.txt", "locked"), FileAttributes.ReadOnly);
        using var link = DirectoryLink.TryCreate(Path.Combine(tree.Root, "sub", "out"), outside.Root);

        var walked = Walk(tree.Root, listing: true);

        walked.Select(e => $"{e.Kind} {e.Relative} {e.Length}").ShouldBe([
            "dir sub 0", "dir sub/deep 0", "dir sub/none 0", "file keep.txt 7", "file sub/.git 15",
            "file sub/deep/empty.txt 0", .. link is null ? Array.Empty<string>() : ["link sub/out 0"], "file sub/readonly.txt 6",
        ], ignoreOrder: true);
        Tallied(() => Walk(tree.Root, listing: true)).PathReads.ShouldBe(0);
        // Guarded removal does not run on macOS, whose stamp knows only files.
        if (OperatingSystem.IsMacOS()) return;
        foreach (var entry in walked)
        {
            var stamp = WorktreeNoFollowDelete.TryStamp(entry.Path).ShouldNotBeNull();
            stamp.Kind.ShouldBe(entry.Kind);
            stamp.Length.ShouldBe(entry.Length);
        }
        Walk(tree.Root, listing: false).ShouldBe(walked);
    }

    [Test]
    public void The_delete_lists_a_folder_for_markers_twice_and_not_once_per_file()
    {
        if (OperatingSystem.IsLinux()) Skip.Test("The Linux delete asks a held descriptor for the two names.");
        using var tree = new Tree();
        for (var i = 0; i < 30; i++) tree.Write($"bin/f{i}.dll", "built");

        var tally = Tallied(() => WorktreeNoFollowDelete.Delete(Path.Combine(tree.Root), preserveNestedRepositories: true));

        tally.MarkerListings.ShouldBe(2);
        tally.MarkerReads.ShouldBe(2 * 30, "both names, before each file");
        tally.PathReads.ShouldBeLessThan(30, "no read per file but the marker question");
        System.IO.Directory.Exists(tree.Root).ShouldBeFalse();
        System.IO.Directory.CreateDirectory(tree.Root);
    }

    // The root's own marker is the outer checkout's, never a nested repository's.
    [Test]
    [Arguments(".git")]
    [Arguments("HEAD")]
    public void A_marker_that_appears_during_the_delete_stops_it(string marker)
    {
        using var tree = new Tree();
        tree.Write("obj/a.txt", "built");
        var directory = Path.Combine(tree.Root, "obj");
        Should.NotThrow(() => WorktreeNestedRepositories.ThrowIfMarkerAppeared(directory, tree.Root));

        tree.Write("obj/" + marker, "ref: refs/heads/x");
        tree.Write(marker, "outer");

        Should.Throw<NestedRepositoryPreservedException>(() => WorktreeNestedRepositories.ThrowIfMarkerAppeared(directory, tree.Root))
            .Paths.ShouldBe(["obj/"]);
        Should.NotThrow(() => WorktreeNestedRepositories.ThrowIfMarkerAppeared(tree.Root, tree.Root));
        Should.NotThrow(() => WorktreeNestedRepositories.ThrowIfMarkerAppeared(directory, null));
    }

    // The same through the real delete: the marker appears while the first file is hashed, and the second one stays.
    [Test]
    [Arguments(".git")]
    [Arguments("HEAD")]
    public void The_delete_asks_for_a_marker_before_each_file(string marker)
    {
        using var tree = new Tree();
        foreach (var file in new[] { "a.txt", "b.txt" }) tree.Write("obj/" + file, "built");
        var sha = WorktreeNoFollowDelete.RegularFileHash(Path.Combine(tree.Root, "obj", "a.txt"))!;
        RemovalApproval.Current.Value = new RemovalApproval.Listing
        {
            Names = ["obj", "obj/a.txt", "obj/b.txt"],
            Kinds = new() { ["obj"] = "dir", ["obj/a.txt"] = "file", ["obj/b.txt"] = "file" },
            Hashes = new() { ["obj/a.txt"] = sha, ["obj/b.txt"] = sha },
        };
        try
        {
            // Both files are hashed once before the walk starts, so the third hash is the walk's first.
            Should.Throw<NestedRepositoryPreservedException>(() => Tallied(
                    () => WorktreeNoFollowDelete.Delete(tree.Root, preserveNestedRepositories: true),
                    _ => { if (WorktreeNoFollowDelete.Tally.Value!.FileHashes == 3) tree.Write("obj/" + marker, "ref: refs/heads/x"); }))
                .Paths.ShouldBe(["obj/"]);
        }
        finally { RemovalApproval.Current.Value = null; }

        System.IO.Directory.GetFiles(Path.Combine(tree.Root, "obj"), "*.txt").Length.ShouldBe(1);
        File.Exists(Path.Combine(tree.Root, "obj", marker)).ShouldBeTrue();
    }

    [Test]
    public void A_write_during_the_hash_makes_the_next_walk_read_the_file_again()
    {
        using var tree = new Tree();
        var path = tree.Write("a.txt", "bytes");
        File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var sha = WorktreeNoFollowDelete.RegularFileHash(path)!;
        var entry = new WorktreeNoFollowDelete.ListedEntry(path, "a.txt", "file", 5);
        var hashed = new Dictionary<string, WorktreeNoFollowDelete.EntryStamp>();
        bool Matches() => WorktreeNoFollowDelete.HasBytes(entry, sha, hashed);

        var reads = 0;
        Tallied(() => Matches().ShouldBeTrue(), _ =>
        {
            // The stamp is the first read of the path and the hash the second.
            if (++reads == 2) File.SetLastWriteTimeUtc(path, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
        });
        reads.ShouldBe(2);

        Tallied(() => Matches().ShouldBeTrue()).FileHashes.ShouldBe(1);
        Tallied(() => Matches().ShouldBeTrue()).FileHashes.ShouldBe(0);
    }

    [Test]
    [Arguments("nul", true)]
    [Arguments("NUL", true)]
    [Arguments("con", true)]
    [Arguments("aux", true)]
    [Arguments("prn", true)]
    [Arguments("com1", true)]
    [Arguments("LPT9", true)]
    [Arguments("com\u00B2", true)]
    [Arguments("CONOUT$", true)]
    [Arguments("nul.txt", true)]
    [Arguments("aux.tar.gz", true)]
    [Arguments("nul .txt", true)]
    [Arguments("foo.", true)]
    [Arguments("foo ", true)]
    [Arguments("a:b", true)]
    [Arguments("a\tb", true)]
    [Arguments("null", false)]
    [Arguments("console", false)]
    [Arguments("com0", true)]
    [Arguments("com10", false)]
    [Arguments("com", false)]
    [Arguments("a.nul", false)]
    [Arguments(".nul", false)]
    [Arguments(" nul", false)]
    [Arguments(".git", false)]
    [Arguments("Antiphon.Server.dll", false)]
    [Arguments("foo~1.txt", false)]
    public void Names_a_plain_Win32_path_cannot_open(string name, bool unsupported) =>
        WorktreePathLimit.IsUnsupportedName(name).ShouldBe(unsupported);

    // The rules for device names changed between Windows versions; what this one really opens must never be wider.
    [Test]
    public void This_Windows_opens_every_name_the_check_lets_through()
    {
        if (!OperatingSystem.IsWindows()) Skip.Test("Asks Windows how it resolves a name.");
        foreach (var stem in new[] { "nul", "con", "aux", "prn", "com0", "com1", "com\u00B9", "lpt0", "lpt9", "conin$", "conout$", "clock$", "foo" })
            foreach (var name in new[] { stem, stem + ".txt", stem + " .txt", stem + ".", stem + " ", "a." + stem, stem + "x" })
            {
                var path = @"C:\work\obj\" + name;
                var opened = Path.GetFullPath(path) == path;
                Console.WriteLine($"'{name}': opened={opened}; refused={WorktreePathLimit.IsUnsupportedName(name)}");
                if (!opened) WorktreePathLimit.IsUnsupportedName(name).ShouldBeTrue(name);
            }
    }

    private static List<WorktreeNoFollowDelete.ListedEntry> Walk(string root, bool listing)
    {
        WorktreeNoFollowDelete.KindsFromListing.Value = listing;
        try { return [.. WorktreeNoFollowDelete.Walk(root).OrderBy(e => e.Relative, StringComparer.Ordinal)]; }
        finally { WorktreeNoFollowDelete.KindsFromListing.Value = null; }
    }

    private static WorktreeNoFollowDelete.ReadTally Tallied(Action read, Action<string>? reading = null)
    {
        var tally = WorktreeNoFollowDelete.Tally.Value = new() { Reading = reading ?? (_ => { }) };
        try { read(); }
        finally { WorktreeNoFollowDelete.Tally.Value = null; }
        return tally;
    }

    private sealed class Tree : IDisposable
    {
        public string Root { get; } = System.IO.Directory.CreateTempSubdirectory("antiphon-tree-listing-").FullName;

        public string Write(string relative, string text)
        {
            var path = Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar));
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }

        public void Directory(string relative) =>
            System.IO.Directory.CreateDirectory(Path.Combine(Root, relative.Replace('/', Path.DirectorySeparatorChar)));

        public void Dispose() => ReadOnlyDirectory.Delete(Root);
    }
}
