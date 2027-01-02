using Antiphon.Server.Application.Services;
using Shouldly;
using TUnit.Core;

namespace Antiphon.Tests.Application;

[Category("Unit")]
public class FileHashMemoryTests
{
    private static readonly DateTime Old = new(2026, 12, 1, 8, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// mutation: no memory. red: the second assertion. mutation: ignore the time, or the size. red: the third, the fourth.
    /// </summary>
    [Test]
    public void A_file_is_read_again_only_when_its_size_or_its_time_changed()
    {
        using var file = new Temp();
        var first = file.Write("one", Old);
        file.Write("two", Old).ShouldBe(first, "same size and time");
        var second = file.Write("two", Old.AddSeconds(1));
        second.ShouldNotBe(first);
        file.Write("three", Old.AddSeconds(1)).ShouldNotBe(second);
    }

    /// <summary>mutation: remember every file. red: the second write of the same moment goes unnoticed.</summary>
    [Test]
    public void A_file_written_just_now_is_always_read()
    {
        using var file = new Temp();
        var now = DateTime.UtcNow;
        file.Write("one", now).ShouldNotBe(file.Write("two", now));
    }

    private sealed class Temp : IDisposable
    {
        private readonly string _path = Path.Combine(Path.GetTempPath(), $"antiphon-hash-{Guid.NewGuid():N}.txt");

        public string Write(string text, DateTime written)
        {
            File.WriteAllText(_path, text);
            File.SetLastWriteTimeUtc(_path, written);
            return FileHashMemory.Read(new FileInfo(_path));
        }

        public void Dispose() => File.Delete(_path);
    }
}
