using System.Diagnostics;

namespace Antiphon.Tests.TestHelpers;

internal static class LiveFixtureText
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int LinuxWouldBlock = 11;
    private static readonly TimeSpan ReadRetryInterval = TimeSpan.FromMilliseconds(10);

    internal static Task<string> ReadPublishedAsync(string path, Func<string, FileShare, Stream>? open = null,
        CancellationToken cancellationToken = default) =>
        WaitForTextCoreAsync(path, static text => !string.IsNullOrWhiteSpace(text), TimeSpan.FromSeconds(5),
            ReadRetryInterval, open, cancellationToken);

    internal static Task<string> ReadWithRetryAsync(string path, TimeSpan timeout,
        CancellationToken cancellationToken = default) =>
        WaitForTextCoreAsync(path, static _ => true, timeout, ReadRetryInterval, null, cancellationToken,
            retryMissing: false);

    internal static Task<string> WaitForTextAsync(string path, Func<string, bool> ready, TimeSpan timeout,
        TimeSpan pollInterval, Func<string, FileShare, Stream>? open = null,
        CancellationToken cancellationToken = default, Func<Task>? checkPending = null) =>
        WaitForTextCoreAsync(path, ready, timeout, pollInterval, open, cancellationToken, checkPending: checkPending);

    private static async Task<string> WaitForTextCoreAsync(string path, Func<string, bool> ready, TimeSpan timeout,
        TimeSpan pollInterval, Func<string, FileShare, Stream>? open, CancellationToken cancellationToken,
        bool retryMissing = true, Func<Task>? checkPending = null)
    {
        var clock = Stopwatch.StartNew();
        IOException? lastReadError = null;
        while (clock.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? text = null;
            try
            {
                text = await ReadAsync(path, open, cancellationToken);
            }
            catch (IOException error) when ((retryMissing && error is FileNotFoundException) || IsSharingViolation(error)
                || error.HResult == LockViolation)
            {
                lastReadError = error;
            }

            if (text is not null && ready(text))
                return text;

            if (checkPending is not null)
                await checkPending();

            var remaining = timeout - clock.Elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining < pollInterval ? remaining : pollInterval, cancellationToken);
        }

        throw new TimeoutException($"Expected fixture content did not appear within {timeout}: {path}", lastReadError);
    }

    internal static async Task<string> ReadAsync(string path,
        Func<string, FileShare, Stream>? open = null, CancellationToken cancellationToken = default)
    {
        // Windows sharing is reciprocal: the reader must share the existing writer's access.
        await using var stream = (open ?? Open)(path, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private static Stream Open(string path, FileShare share) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, share, 4096, useAsync: true);

    // On Linux an exclusive FileStream share is enforced with flock, which reports EWOULDBLOCK.
    private static bool IsSharingViolation(IOException error) =>
        error.HResult == SharingViolation || (OperatingSystem.IsLinux() && error.HResult == LinuxWouldBlock);
}
