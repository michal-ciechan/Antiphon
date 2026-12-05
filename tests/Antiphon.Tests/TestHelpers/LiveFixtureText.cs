using System.Diagnostics;

namespace Antiphon.Tests.TestHelpers;

internal static class LiveFixtureText
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int LinuxWouldBlock = 11;

    internal static Task<string> ReadPublishedAsync(string path, Func<string, FileShare, Stream>? open = null,
        CancellationToken cancellationToken = default) =>
        WaitForTextCoreAsync(path, static text => !string.IsNullOrWhiteSpace(text), TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(10), open, cancellationToken, retryLockViolation: true);

    internal static Task<string> WaitForTextAsync(string path, Func<string, bool> ready, TimeSpan timeout,
        TimeSpan pollInterval, Func<string, FileShare, Stream>? open = null) =>
        WaitForTextCoreAsync(path, ready, timeout, pollInterval, open, CancellationToken.None, retryLockViolation: false);

    private static async Task<string> WaitForTextCoreAsync(string path, Func<string, bool> ready, TimeSpan timeout,
        TimeSpan pollInterval, Func<string, FileShare, Stream>? open, CancellationToken cancellationToken,
        bool retryLockViolation)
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
            catch (IOException error) when (error is FileNotFoundException || IsSharingViolation(error)
                || (retryLockViolation && error.HResult == LockViolation))
            {
                lastReadError = error;
            }

            if (text is not null && ready(text))
                return text;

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
