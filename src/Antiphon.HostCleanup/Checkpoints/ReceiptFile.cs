using Antiphon.HostCleanup.Checkpoints;
using System.Text;

namespace Antiphon.Checkpoints;

/// <summary>Read receipts only through a bounded, regular-file, verified handle.</summary>
public static class ReceiptFile
{
    public static byte[] ReadBytes(string path, CancellationToken cancellationToken = default) =>
        ReadBytes(CheckpointCleanupDefaults.Context, path, cancellationToken);

    public static byte[] ReadBytes(CheckpointCleanupContext context, string path, CancellationToken cancellationToken = default)
    {
        try
        {
            // Windows metadata lookup refuses pipe/device namespaces before CreateFile.
            // Linux CheckpointFileReader uses statx(AT_SYMLINK_NOFOLLOW), O_NOFOLLOW,
            // O_NONBLOCK and then statx on the retained descriptor before reading.
            var seen = Seen(context, path);
            return CheckpointFileReader.ReadBytes(context, Path.GetDirectoryName(Path.GetFullPath(path))!, path, 64 * 1024 * 1024, seen, null, cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        { throw new IOException("receipt-read-refused: " + path + ": " + ex.Message, ex); }
    }

    // Digest's refusals without the read (CheckpointFileReader.Verify): the same checks, bound and message.
    public static void Verify(CheckpointCleanupContext context, string path, CancellationToken cancellationToken = default) =>
        Guarded<object?>(context, path, (root, seen) =>
        {
            CheckpointFileReader.Verify(context, root, path, CheckpointFileReader.ContentLimit, seen, cancellationToken);
            return null;
        });

    public static (long Length, string Sha256) Digest(CheckpointCleanupContext context, string path,
        CancellationToken cancellationToken = default) =>
        Guarded(context, path, (root, seen) =>
            CheckpointFileReader.Digest(context, root, path, CheckpointFileReader.ContentLimit, seen, cancellationToken));

    // Windows: the attributes, read once for this check and for the reader's own check before it opens the file.
    private static FileAttributes? Seen(CheckpointCleanupContext context, string path)
    {
        if (context.Io.Platform != CheckpointPlatform.Windows) return null;
        var seen = context.Io.Attributes(path);
        if ((seen & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new IOException("receipt-nonregular: " + path);
        return seen;
    }

    private static T Guarded<T>(CheckpointCleanupContext context, string path, Func<string, FileAttributes?, T> read)
    {
        try
        {
            var seen = Seen(context, path);
            return read(Path.GetDirectoryName(Path.GetFullPath(path))!, seen);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException)
        { throw new IOException("receipt-read-refused: " + path + ": " + ex.Message, ex); }
    }

    public static string ReadText(string path) => ReadText(CheckpointCleanupDefaults.Context, path);

    /// <summary>Qualification input must not hide malformed bytes behind replacement characters.</summary>
    public static string ReadStrictText(string path) => ReadStrictText(CheckpointCleanupDefaults.Context, path);

    public static string ReadStrictText(CheckpointCleanupContext context, string path, CancellationToken cancellationToken = default)
    {
        ReadOnlySpan<byte> bytes = ReadBytes(context, path, cancellationToken);
        Encoding encoding = new UTF8Encoding(false, true);
        var preamble = 0;
        // Keep the BOM formats accepted by the legacy reader, with throwing decoders for each.
        // UTF-32 LE must precede UTF-16 LE because their preambles overlap.
        if (bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe, 0, 0]))
        { encoding = new UTF32Encoding(false, false, true); preamble = 4; }
        else if (bytes.StartsWith((ReadOnlySpan<byte>)[0, 0, 0xfe, 0xff]))
        { encoding = new UTF32Encoding(true, false, true); preamble = 4; }
        else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xff, 0xfe]))
        { encoding = new UnicodeEncoding(false, false, true); preamble = 2; }
        else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xfe, 0xff]))
        { encoding = new UnicodeEncoding(true, false, true); preamble = 2; }
        else if (bytes.StartsWith((ReadOnlySpan<byte>)[0xef, 0xbb, 0xbf]))
            preamble = 3;
        try { return encoding.GetString(bytes[preamble..]); }
        catch (DecoderFallbackException ex) { throw new IOException("receipt-invalid-encoding", ex); }
    }

    public static string ReadText(CheckpointCleanupContext context, string path, CancellationToken cancellationToken = default)
    {
        using var reader = new StreamReader(new MemoryStream(ReadBytes(context, path, cancellationToken)));
        return reader.ReadToEnd();
    }
}
