using System.Diagnostics;

namespace Antiphon.Tests.TestHelpers;

internal static class LiveFixtureText
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int LinuxWouldBlock = 11;
    private const int MacOSWouldBlock = 35;
    private const FileShare LiveShare = FileShare.ReadWrite | FileShare.Delete;
    private static readonly TimeSpan DefaultReadBudget = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ReadRetryInterval = TimeSpan.FromMilliseconds(10);

    internal static Task<string> ReadPublishedAsync(string path, Func<string, FileShare, Stream>? open = null,
        CancellationToken cancellationToken = default) =>
        WaitForTextCoreAsync(path, static text => !string.IsNullOrWhiteSpace(text), DefaultReadBudget,
            ReadRetryInterval, open, cancellationToken);

    internal static Task<string> ReadWithRetryAsync(string path, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        WaitForTextCoreAsync(path, static _ => true, timeout ?? DefaultReadBudget, ReadRetryInterval, null, cancellationToken,
            retryMissing: false);

    internal static async Task<string[]> ReadLinesWithRetryAsync(string path, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        SplitLines(await ReadWithRetryAsync(path, timeout, cancellationToken).ConfigureAwait(false));

    internal static async Task<string[]> ReadCompleteLinesWithRetryAsync(string path, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default) =>
        CompleteLines(await ReadWithRetryAsync(path, timeout, cancellationToken).ConfigureAwait(false));

    private static string[] CompleteLines(string text)
    {
        // A later snapshot may see the writer finish the last record.
        var end = text.LastIndexOf('\n');
        if (end < 0) return [];
        var lines = text[..end].Split('\n');
        for (var i = 0; i < lines.Length; i++)
            if (lines[i].EndsWith('\r'))
                lines[i] = lines[i][..^1];
        return lines;
    }

    internal static string[] SplitLines(string text)
    {
        using var reader = new StringReader(text);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return lines.ToArray();
    }

    internal static Task<byte[]> ReadBytesWithRetryAsync(string path, CancellationToken cancellationToken = default) =>
        WaitForReadAsync(path, async ct =>
        {
            using var stream = Open(path, LiveShare);
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, ct).ConfigureAwait(false);
            return bytes.ToArray();
        }, static _ => true, DefaultReadBudget, ReadRetryInterval, cancellationToken, retryMissing: false);

    internal static Task<string> WaitForTextAsync(string path, Func<string, bool> ready, TimeSpan timeout,
        TimeSpan pollInterval, Func<string, FileShare, Stream>? open = null,
        CancellationToken cancellationToken = default, Func<Task>? checkPending = null) =>
        WaitForTextCoreAsync(path, ready, timeout, pollInterval, open, cancellationToken, checkPending: checkPending);

    private static Task<string> WaitForTextCoreAsync(string path, Func<string, bool> ready, TimeSpan timeout,
        TimeSpan pollInterval, Func<string, FileShare, Stream>? open, CancellationToken cancellationToken,
        bool retryMissing = true, Func<Task>? checkPending = null) =>
        WaitForReadAsync(path, ct => ReadAsync(path, open, ct), ready, timeout, pollInterval, cancellationToken,
            retryMissing, checkPending);

    private static async Task<T> WaitForReadAsync<T>(string path, Func<CancellationToken, Task<T>> read,
        Func<T, bool> ready, TimeSpan timeout, TimeSpan pollInterval, CancellationToken cancellationToken,
        bool retryMissing, Func<Task>? checkPending = null) where T : class
    {
        var clock = Stopwatch.StartNew();
        IOException? lastReadError = null;
        while (timeout == Timeout.InfiniteTimeSpan || clock.Elapsed < timeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            T? value = null;
            try
            {
                value = await read(cancellationToken).ConfigureAwait(false);
            }
            catch (IOException error) when ((retryMissing && error is FileNotFoundException) || IsTransientReadError(error))
            {
                lastReadError = error;
            }

            if (value is not null && ready(value))
                return value;

            if (checkPending is not null)
                await checkPending().ConfigureAwait(false);

            var remaining = timeout == Timeout.InfiniteTimeSpan ? pollInterval : timeout - clock.Elapsed;
            if (remaining > TimeSpan.Zero)
                await Task.Delay(remaining < pollInterval ? remaining : pollInterval, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException($"Expected fixture content did not appear within {timeout}: {path}", lastReadError);
    }

    internal static async Task<string> ReadAsync(string path,
        Func<string, FileShare, Stream>? open = null, CancellationToken cancellationToken = default)
    {
        // Windows sharing is reciprocal: the reader must share the existing writer's access.
        using var stream = (open ?? Open)(path, LiveShare);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Stream Open(string path, FileShare share) =>
        new FileStream(path, FileMode.Open, FileAccess.Read, share, 4096, useAsync: true);

    // On Linux and macOS an exclusive FileStream share is enforced with flock, which reports EWOULDBLOCK
    // (errno 11 on Linux, 35 on macOS).
    internal static bool IsTransientReadError(IOException error) =>
        error.HResult is SharingViolation or LockViolation
        || (OperatingSystem.IsLinux() && error.HResult == LinuxWouldBlock)
        || (OperatingSystem.IsMacOS() && error.HResult == MacOSWouldBlock);
}
