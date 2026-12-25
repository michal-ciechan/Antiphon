using System.Text;
using Antiphon.Tests.TestHelpers;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Unit")]
public sealed class LiveFixtureFileSharingTests
{
    private const string Marker = "wrapper start";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    [Test]
    public async Task Wait_retries_until_an_exclusive_writer_releases_the_marker()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, Marker);
            Task<string> read;
            using (File.Open(path, FileMode.Append, FileAccess.Write, FileShare.None))
                read = WaitForMarkerAsync(path, TimeSpan.FromSeconds(5));

            (await read).ShouldBe(Marker);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Wait_reports_the_path_and_sharing_error_if_the_writer_stays_exclusive()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, Marker);
            using var writer = File.Open(path, FileMode.Append, FileAccess.Write, FileShare.None);
            var error = await Should.ThrowAsync<TimeoutException>(() => WaitForMarkerAsync(path, TimeSpan.FromMilliseconds(150)));
            error.Message.ShouldContain(path);
            error.InnerException.ShouldBeOfType<IOException>();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Wait_reads_the_marker_while_a_shared_writer_is_still_open()
    {
        var path = Path.GetTempFileName();
        try
        {
            await using var writer = new StreamWriter(File.Open(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
            await writer.WriteAsync(Marker);
            await writer.FlushAsync();

            (await WaitForMarkerAsync(path, TimeSpan.FromSeconds(5))).ShouldBe(Marker);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Test]
    public async Task Wait_retries_a_byte_range_lock_violation_and_returns_the_marker()
    {
        var attempts = 0;
        var observed = await LiveFixtureText.WaitForTextAsync(
            "locked-marker", IsReady, TimeSpan.FromSeconds(5), PollInterval, (_, _) =>
            {
                if (++attempts == 1)
                    throw new IOException("fixture byte range is locked", unchecked((int)0x80070021));

                return new MemoryStream(Encoding.UTF8.GetBytes(Marker));
            });

        observed.ShouldBe(Marker);
        attempts.ShouldBe(2);
    }

    [Test]
    public async Task Wait_propagates_other_io_errors()
    {
        var attempts = 0;
        var expected = new IOException("fixture read failed");
        var observed = await Should.ThrowAsync<IOException>(() => LiveFixtureText.WaitForTextAsync(
            "unreadable-marker", IsReady, TimeSpan.FromSeconds(5), PollInterval, (_, _) =>
            {
                attempts++;
                throw expected;
            }));
        observed.ShouldBeSameAs(expected);
        attempts.ShouldBe(1);
    }

    private static Task<string> WaitForMarkerAsync(string path, TimeSpan timeout) =>
        LiveFixtureText.WaitForTextAsync(path, IsReady, timeout, PollInterval);

    private static bool IsReady(string text) => text.Contains(Marker, StringComparison.Ordinal);
}
