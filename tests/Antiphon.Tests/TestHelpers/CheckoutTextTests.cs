using System.Collections.Concurrent;
using System.Text;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.TestHelpers;

// CheckoutText reads checkout files once per host, many at a time, for the repository invariants. Each case writes its own
// files under an owned temp root, so no two cases share a cached path.
[Category("Unit")]
public sealed class CheckoutTextTests
{
    [Test]
    public void ReadAll_returns_each_file_as_ReadAllText_reads_it_in_order()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var paths = Enumerable.Range(0, CheckoutText.Readers * 2 + 3).Select(index => Path.Combine(root, $"f{index}.cs")).ToList();
            for (var index = 0; index < paths.Count; index++)
                File.WriteAllText(paths[index], $"// file {index}\r\nclass C{index} {{ }}\n");
            File.WriteAllText(paths[1], "// with a byte order mark\n", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var asked = paths.AsEnumerable().Reverse().Append(paths[3]).ToList();

            CheckoutText.ReadAll(asked).ShouldBe(asked.Select(File.ReadAllText).ToArray());
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    public void A_file_read_once_is_shared_and_not_read_again()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var path = Path.Combine(root, "shared.cs");
            File.WriteAllText(path, "first");
            var first = CheckoutText.ReadAll([path, Path.Combine(root, ".", "shared.cs")]);
            File.WriteAllText(path, "second");

            first.ShouldBe(["first", "first"]);
            CheckoutText.Read(path).ShouldBeSameAs(first[0], "the checkout does not change while the host runs");
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    public void A_file_that_cannot_be_read_throws_its_own_error_and_is_not_kept()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var present = Path.Combine(root, "present.cs");
            var missing = Path.Combine(root, "missing.cs");
            File.WriteAllText(present, "here");

            Should.Throw<FileNotFoundException>(() => CheckoutText.ReadAll([present, missing]));
            File.WriteAllText(missing, "now here");

            CheckoutText.ReadAll([present, missing]).ShouldBe(["here", "now here"]);
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    public void ForEach_hands_over_every_file_once_on_its_own_threads_and_keeps_none()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var paths = Enumerable.Range(0, CheckoutText.Readers * 3).Select(index => Path.Combine(root, $"walk{index}.md")).ToArray();
            for (var index = 0; index < paths.Length; index++)
                File.WriteAllText(paths[index], $"line {index}");
            var cached = Path.Combine(root, "cached.md");
            File.WriteAllText(cached, "cached before");
            CheckoutText.Read(cached);
            File.WriteAllText(cached, "changed on disk");
            var walked = paths.Append(cached).ToArray();

            var seen = new ConcurrentDictionary<int, string>();
            var onPool = 0;
            CheckoutText.ForEach(walked, (index, text) =>
            {
                seen.TryAdd(index, text).ShouldBeTrue($"index {index} came twice");
                if (Thread.CurrentThread.IsThreadPoolThread)
                    Interlocked.Increment(ref onPool);
            });

            seen.OrderBy(pair => pair.Key).Select(pair => pair.Value)
                .ShouldBe(paths.Select((_, index) => $"line {index}").Append("cached before"));
            onPool.ShouldBe(0, "a reader blocked on a scan must not hold a thread-pool worker");
            File.WriteAllText(paths[0], "rewritten");
            CheckoutText.Read(paths[0]).ShouldBe("rewritten", "ForEach keeps no text");
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }

    [Test]
    public void ForEach_throws_the_readers_own_error()
    {
        var root = OwnedTempRoot.CreateOwned();
        try
        {
            var present = Path.Combine(root, "present.md");
            File.WriteAllText(present, "here");

            Should.Throw<FileNotFoundException>(() => CheckoutText.ForEach([present, Path.Combine(root, "missing.md")], (_, _) => { }));
        }
        finally
        {
            OwnedTempRoot.Release(root);
        }
    }
}
