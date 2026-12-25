using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text;
using Antiphon.IO.ReadThrough;
using Shouldly;

namespace Antiphon.IO.ReadThrough.Tests;

/// <summary>
/// The read-through file system: a settled file's text is kept and served while its length and write time are
/// unchanged, any change is read again, and many files are read at once on threads of their own.
/// </summary>
[Category("Unit")]
public class ReadThroughFileSystemTests
{
    private static readonly string Root = OperatingSystem.IsWindows() ? @"C:\data" : "/data";
    private static readonly DateTime Settled = DateTime.UtcNow.AddHours(-1);

    private static (MockFileSystem Disk, ReadThroughFileSystem Fs) Create()
    {
        var disk = new MockFileSystem();
        disk.Directory.CreateDirectory(Root);
        return (disk, new ReadThroughFileSystem(disk));
    }

    private static string At(string name) => Path.Combine(Root, name);

    private static void Put(MockFileSystem disk, string path, string text, DateTime? written = null)
    {
        disk.File.WriteAllText(path, text);
        disk.File.SetLastWriteTimeUtc(path, written ?? Settled);
    }

    [Test]
    public void A_settled_file_is_kept_and_served_from_memory_while_unchanged()
    {
        var (disk, fs) = Create();
        Put(disk, At("a.cs"), "class A { }");

        var first = fs.File.ReadAllText(At("a.cs"));

        first.ShouldBe("class A { }");
        fs.File.ReadAllText(At("a.cs")).ShouldBeSameAs(first);
        fs.File.ReadAllText(Path.Combine(Root, ".", "a.cs")).ShouldBeSameAs(first, "another spelling of the same path");
        fs.File.ReadAllText(At("a.cs"), Encoding.UTF8).ShouldBeSameAs(first, "UTF-8 that replaces invalid bytes reads the same text");
        fs.CachedFiles.ShouldBe(1);
        fs.CachedChars.ShouldBe(first.Length);
        fs.Forget(At("a.cs"));
        fs.CachedFiles.ShouldBe(0);
        fs.CachedChars.ShouldBe(0);
    }

    [Test]
    public void A_rewrite_by_anyone_is_read_again_even_at_the_same_length()
    {
        var (disk, fs) = Create();
        Put(disk, At("a.cs"), "alpha");
        fs.File.ReadAllText(At("a.cs")).ShouldBe("alpha");

        Put(disk, At("a.cs"), "omega", Settled.AddMinutes(1));

        fs.File.ReadAllText(At("a.cs")).ShouldBe("omega");
        fs.CachedChars.ShouldBe(5);
    }

    [Test]
    public void A_recently_written_file_is_read_but_not_kept()
    {
        var (disk, fs) = Create();
        var recent = DateTime.UtcNow.AddSeconds(-1);
        Put(disk, At("a.cs"), "alpha", recent);

        fs.File.ReadAllText(At("a.cs")).ShouldBe("alpha");
        fs.CachedFiles.ShouldBe(0);

        // A same-length rewrite inside one tick of the write-time clock leaves the stamp as it was.
        Put(disk, At("a.cs"), "omega", recent);
        fs.File.ReadAllText(At("a.cs")).ShouldBe("omega");
    }

    [Test]
    public void Changes_through_the_file_system_drop_the_kept_text()
    {
        var (disk, fs) = Create();
        Put(disk, At("a.cs"), "alpha");
        Put(disk, At("b.cs"), "bravo");
        fs.ReadAll([At("a.cs"), At("b.cs")]);
        fs.CachedFiles.ShouldBe(2);

        using (fs.File.Open(At("a.cs"), FileMode.Open, FileAccess.Read)) { }
        fs.CachedFiles.ShouldBe(2, "a read-only open changes nothing");

        fs.File.WriteAllText(At("a.cs"), "omega");
        disk.File.SetLastWriteTimeUtc(At("a.cs"), Settled);
        fs.File.ReadAllText(At("a.cs")).ShouldBe("omega", "the write dropped the text even though the stamp came back");

        fs.File.Move(At("a.cs"), At("b.cs"), overwrite: true);
        disk.File.SetLastWriteTimeUtc(At("b.cs"), Settled);
        fs.File.ReadAllText(At("b.cs")).ShouldBe("omega");
        Should.Throw<FileNotFoundException>(() => fs.File.ReadAllText(At("a.cs")));
        fs.File.Delete(At("b.cs"));
        fs.CachedFiles.ShouldBe(0);
    }

    [Test]
    public async Task Lines_are_split_from_the_kept_text_as_File_ReadAllLines_splits_them()
    {
        var (disk, fs) = Create();
        Put(disk, At("l.txt"), "one\r\ntwo\nthree\rfour\n\nsix\n");
        string[] expected = ["one", "two", "three", "four", "", "six"];

        fs.File.ReadAllLines(At("l.txt")).ShouldBe(expected);
        fs.File.ReadLines(At("l.txt")).ShouldBe(expected);
        fs.File.ReadAllLines(At("l.txt"), Encoding.UTF8).ShouldBe(expected);
        (await fs.File.ReadAllLinesAsync(At("l.txt"))).ShouldBe(expected);
        var streamed = new List<string>();
        await foreach (var line in fs.File.ReadLinesAsync(At("l.txt"))) streamed.Add(line);
        streamed.ShouldBe(expected);
        (await fs.File.ReadAllTextAsync(At("l.txt"))).ShouldBeSameAs(fs.File.ReadAllText(At("l.txt")));
        fs.CachedFiles.ShouldBe(1);
    }

    [Test]
    public void Other_encodings_read_the_disk_and_keep_nothing()
    {
        var (disk, fs) = Create();
        disk.File.WriteAllText(At("e.txt"), "h\u00e9llo");
        disk.File.SetLastWriteTimeUtc(At("e.txt"), Settled);

        fs.File.ReadAllText(At("e.txt"), Encoding.Latin1).ShouldBe("h\u00c3\u00a9llo");
        fs.File.ReadAllLines(At("e.txt"), Encoding.Latin1).ShouldBe(["h\u00c3\u00a9llo"]);
        fs.File.ReadAllText(At("e.txt"), new UTF8Encoding(false, throwOnInvalidBytes: true)).ShouldBe("h\u00e9llo");
        fs.CachedFiles.ShouldBe(0);
    }

    [Test]
    public void A_missing_file_throws_and_is_tried_again_later()
    {
        var (disk, fs) = Create();

        Should.Throw<FileNotFoundException>(() => fs.File.ReadAllText(At("late.cs")));
        Put(disk, At("late.cs"), "here");

        fs.File.ReadAllText(At("late.cs")).ShouldBe("here");
    }

    [Test]
    public void ReadAll_returns_each_text_in_order_and_throws_the_first_failure()
    {
        var (disk, fs) = Create();
        var paths = Enumerable.Range(0, 40).Select(i => At($"f{i}.cs")).ToList();
        for (var i = 0; i < paths.Count; i++) Put(disk, paths[i], $"class C{i} {{ }}");
        var asked = paths.AsEnumerable().Reverse().Append(paths[3]).ToList();

        fs.ReadAll(asked).ShouldBe(asked.Select(path => disk.File.ReadAllText(path)).ToArray());
        fs.CachedFiles.ShouldBe(40);

        var error = Should.Throw<FileNotFoundException>(() => fs.ReadAll([paths[0], At("missing-1.cs"), At("missing-2.cs")]));
        error.Message.ShouldContain("missing-1.cs");
        fs.Prefetch([paths[1], At("missing-1.cs"), ""]);
    }

    [Test]
    public void ForEach_visits_every_file_once_and_adds_no_thread_pool_workers()
    {
        var (disk, fs) = Create();
        var paths = Enumerable.Range(0, 48).Select(i => At($"w{i}.md")).ToArray();
        for (var i = 0; i < paths.Length; i++) Put(disk, paths[i], $"line {i}");
        var caller = Thread.CurrentThread;
        var seen = new string?[paths.Length];
        var visits = 0;
        var pooled = 0;

        fs.ForEach(paths, (index, text) =>
        {
            Interlocked.Increment(ref visits);
            seen[index] = text;
            if (Thread.CurrentThread != caller && Thread.CurrentThread.IsThreadPoolThread) Interlocked.Increment(ref pooled);
        });

        visits.ShouldBe(paths.Length);
        seen.ShouldBe(paths.Select((_, i) => (string?)$"line {i}"));
        pooled.ShouldBe(0, "a reader blocked on the disk must not hold a thread-pool worker");
        Should.Throw<InvalidOperationException>(() => fs.ForEach(paths, (index, _) =>
        {
            if (index is 5 or 9) throw new InvalidOperationException($"visit {index}");
        })).Message.ShouldBe("visit 5");
    }

    [Test]
    public void Warm_reads_in_the_background_and_skips_what_it_cannot_read()
    {
        var (disk, fs) = Create();
        var paths = Enumerable.Range(0, 50).Select(i => At($"s{i}.cs")).ToList();
        foreach (var path in paths) Put(disk, path, "class S { }");
        Put(disk, At("recent.cs"), "class R { }", DateTime.UtcNow);

        var warm = fs.Warm(paths.Append(At("missing.cs")).Append(At("recent.cs")).Append(paths[0]));

        warm.Completion.Wait(TimeSpan.FromSeconds(30)).ShouldBeTrue();
        warm.Total.ShouldBe(52);
        warm.Read.ShouldBe(51);
        warm.Failed.ShouldBe(1);
        fs.CachedFiles.ShouldBe(50, "the recently written file was read but not kept");
        fs.Warm([]).Completion.IsCompleted.ShouldBeTrue();
        fs.Clear();
        fs.CachedFiles.ShouldBe(0);
        fs.CachedChars.ShouldBe(0);
    }

    [Test]
    public void Options_are_checked_and_Shared_is_one_instance_over_the_disk()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => new ReadThroughFileSystem(new MockFileSystem(), new ReadThroughOptions { Readers = 0 }));
        Should.Throw<ArgumentOutOfRangeException>(() => new ReadThroughFileSystem(new MockFileSystem(), new ReadThroughOptions { SettleTime = TimeSpan.FromSeconds(-1) }));
        ReadThroughFileSystem.Shared.ShouldBeSameAs(ReadThroughFileSystem.Shared);
        ReadThroughFileSystem.Shared.Inner.ShouldBeOfType<FileSystem>();
    }

    [Test]
    public void On_disk_texts_match_System_IO_and_concurrent_readers_agree()
    {
        string dir = Path.Combine(Path.GetTempPath(), "read-through-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var fs = new ReadThroughFileSystem(new FileSystem());
            var cases = new (string Name, Action<string> Write)[]
            {
                ("text", p => File.WriteAllText(p, "h\u00e9llo\r\nworld\n")),
                ("empty", p => File.WriteAllText(p, "")),
                ("utf8-bom", p => File.WriteAllText(p, "bom", Encoding.UTF8)),
                ("unicode", p => File.WriteAllText(p, "wide\nlines", Encoding.Unicode)),
                ("invalid-utf8", p => File.WriteAllBytes(p, [0x61, 0xFF, 0x62, 0xC3])),
            };
            foreach (var c in cases)
            {
                string path = Path.Combine(dir, c.Name + ".txt");
                c.Write(path);
                File.SetLastWriteTimeUtc(path, Settled);
                fs.File.ReadAllText(path).ShouldBe(File.ReadAllText(path), c.Name);
                fs.File.ReadAllText(path).ShouldBe(File.ReadAllText(path), c.Name + " kept");
                fs.File.ReadAllLines(path).ShouldBe(File.ReadAllLines(path), c.Name + " lines");
            }
            fs.CachedFiles.ShouldBe(cases.Length);

            string shared = Path.Combine(dir, "shared.cs");
            File.WriteAllText(shared, new string('x', 100_000));
            File.SetLastWriteTimeUtc(shared, Settled);
            var texts = new string[8];
            using var start = new Barrier(texts.Length);
            var readers = Enumerable.Range(0, texts.Length).Select(i => new Thread(() =>
            {
                start.SignalAndWait();
                texts[i] = fs.File.ReadAllText(shared);
            })).ToArray();
            foreach (var reader in readers) reader.Start();
            foreach (var reader in readers) reader.Join();
            texts.ShouldAllBe(text => text == File.ReadAllText(shared));
            fs.File.ReadAllText(shared).ShouldBeSameAs(fs.File.ReadAllText(shared));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
