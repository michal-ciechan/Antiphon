using System.Collections.Concurrent;
using System.Text;
using Antiphon.Server.Domain.Entities;
using Antiphon.Server.Domain.Enums;

namespace Antiphon.Server.Application.Services;

/// <summary>
/// CARD-2871. The queue types a body over the terminal's limit as a pointer to an inbox file and stores that pointer as
/// the row's body (<see cref="TypedBodySpill"/>). A receipt that knows only the original body asks here whether the
/// row's pointer stands for it; then the expected prompt is <see cref="SessionQueuedMessage.Body"/>.
/// </summary>
internal static class OwnedSpillPointer
{
    internal enum FileContent { Same, Different, Missing, Unknown }

    /// <summary>How long a caller waits for one inbox file.</summary>
    private static readonly TimeSpan ReadWait = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Reads that outlasted their wait, by file. While one is still running, its folder is not asked again, so a disk
    /// that does not answer costs one wait and one thread, however many notices and passes follow.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Task<FileContent>> Unanswered = new(StringComparer.Ordinal);

    /// <summary>The row's body is a pointer to the inbox file of exactly this row.</summary>
    internal static bool Is(SessionQueuedMessage row) =>
        row.Body.Contains(TypedBodySpill.PointerHeadline, StringComparison.Ordinal)
        && row.Body.Contains(TypedBodySpill.InboxRelativePath(row.Id.ToString("D")), StringComparison.Ordinal);

    /// <summary>
    /// Whether the row's own pointer leads to <paramref name="body"/>. The text held on the row decides while it is
    /// there. The queue drops it with the complete UserPrompt; from then on the file in the session's folder decides.
    /// Without a file to read, because a runner has it or because it was deleted since, the queue's own release is the
    /// evidence: the file is written before the pointer is typed, and without it no pointer is typed. The row must then
    /// still carry <paramref name="digest"/>, the content digest the source gave it. A file that is there and differs,
    /// or that cannot be read, proves nothing.
    /// </summary>
    internal static async Task<bool> LeadsToAsync(
        SessionQueuedMessage row, string body, string? digest, AgentSession? session, CancellationToken ct) =>
        await FindContentAsync(row, body, digest, session, ct) == FileContent.Same;

    /// <summary>
    /// The same question for a caller that must tell "not this text" from <see cref="FileContent.Unknown"/>, a file
    /// that cannot be read just now.
    /// </summary>
    internal static async Task<FileContent> FindContentAsync(
        SessionQueuedMessage row, string body, string? digest, AgentSession? session, CancellationToken ct)
    {
        if (!Is(row)) return FileContent.Different;
        if (row.RemoteSpillBody is { } held) return held == body ? FileContent.Same : FileContent.Different;
        if (session is null || session.Id != row.AgentSessionId) return FileContent.Missing;
        var stem = row.Id.ToString("D");
        var released = digest is not null && row.ContentDigest == digest
            && row.RemoteSpillRelativePath == TypedBodySpill.InboxRelativePath(stem)
            && row.DeliveryVerdict is DeliveryVerdict.Delivered or DeliveryVerdict.LateConfirmed;
        var withoutFile = released ? FileContent.Same : FileContent.Missing;
        if (!string.IsNullOrWhiteSpace(session.RunnerCwd)) return withoutFile;
        if (string.IsNullOrWhiteSpace(session.Cwd)) return FileContent.Missing;
        var path = TypedBodySpill.InboxAbsolutePath(session.Cwd, stem);
        var content = await ReadAsync(path, () => Compare(path, body), ReadWait, ct);
        return content == FileContent.Missing ? withoutFile : content;
    }

    /// <summary>
    /// Runs <paramref name="read"/> off the caller's thread and waits at most <paramref name="wait"/>. A read that
    /// takes longer goes on alone, and a later call for the same file collects its answer.
    /// </summary>
    internal static async Task<FileContent> ReadAsync(
        string path, Func<FileContent> read, TimeSpan wait, CancellationToken ct)
    {
        var folder = Path.GetDirectoryName(path);
        if (Unanswered.Any(r => !r.Value.IsCompleted && Path.GetDirectoryName(r.Key) == folder))
            return FileContent.Unknown;
        if (!Unanswered.TryRemove(path, out var running))
            running = Task.Run(read, CancellationToken.None);
        try
        {
            return await running.WaitAsync(wait, ct);
        }
        catch (TimeoutException) when (!running.IsCompleted)
        {
            Unanswered[path] = running;
            return FileContent.Unknown;
        }
    }

    /// <summary>Compares the bytes the queue wrote. A file of another length is not read.</summary>
    internal static FileContent Compare(string path, string body)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var expected = Encoding.UTF8.GetBytes(body);
            if (file.Length != expected.Length) return FileContent.Different;
            var actual = new byte[expected.Length];
            file.ReadExactly(actual);
            return actual.AsSpan().SequenceEqual(expected) ? FileContent.Same : FileContent.Different;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileContent.Missing;
        }
        catch (Exception)
        {
            // Locked, denied, a folder in its place, cut while it was read: nothing is known about the text.
            return FileContent.Unknown;
        }
    }
}
