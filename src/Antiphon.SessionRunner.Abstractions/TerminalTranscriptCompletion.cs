using Antiphon.SessionRunner.Contracts;

namespace Antiphon.SessionRunner;

/// <summary>Reader-owned end-of-file proof, never inferred from a session status or quiet timer.</summary>
internal sealed class TerminalTranscriptCompletion
{
    private volatile bool _complete;
    private bool _parseFailed;
    private readonly string _bindingId = Guid.NewGuid().ToString("N");
    private long _parsedThrough;
    private bool _incomplete;
    private bool _shortened;
    internal bool IsComplete => _complete;
    internal void Invalidate() => _complete = false;
    internal void ParseFailed() { _parseFailed = true; _complete = false; }
    internal void ObserveLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        try { using var parsed = System.Text.Json.JsonDocument.Parse(line); }
        catch (System.Text.Json.JsonException) { ParseFailed(); }
    }

    // Codex and Grok poll under ReadGate. Only publish progress after normalization, including
    // non-entry rows such as token_count. Terminal completion still requires child exit.
    internal void RecordProgress(long consumed, bool incomplete)
    {
        _parsedThrough = consumed;
        _incomplete = incomplete;
    }

    internal void ObserveLength(long length) => _shortened |= length < _parsedThrough;

    internal RunnerTranscriptReadiness LiveReadiness(TerminalSeatReleaseObservation reader, string? path)
    {
        if (path is null) return new("Unknown", null, 0, 0, "unbound_or_revoked");
        // Snapshots hold the entries lock, which the poller also needs. Never wait here.
        if (!reader.ReadGate.Wait(0)) return new("Behind", null, 0, 0, "read_in_flight");
        try
        {
            if (reader.CurrentLength(path) is not long length)
                return new("Unknown", null, 0, 0, "file_identity_unproved");
            ObserveLength(length);
            RunnerTranscriptReadiness Result(string status, string reason) =>
                new(status, _bindingId, _parsedThrough, length, reason);
            if (_shortened) return Result("Unknown", "file_shortened");
            if (_parseFailed) return Result("Unknown", "parse_failed");
            if (_parsedThrough < length) return Result("Behind", "unread_suffix");
            if (_incomplete) return Result("Unknown", "incomplete_record");
            return Result("Ready", "complete_current_file");
        }
        finally { reader.ReadGate.Release(); }
    }

    // Called after processing the bytes, under the tailer's read gate. Missing files, unread
    // suffixes, partial lines and parser faults remain incomplete, even after the exit grace.
    internal bool Observe(string path, long consumed, int pending, DateTime? exitedAt, TimeSpan settle,
        bool currentFile, bool? probedExists = null, long probedLength = 0)
    {
        _complete = false;
        if (exitedAt is null || DateTime.UtcNow - exitedAt < settle) return false;
        try
        {
            bool fileExists;
            long fileLength;
            if (probedExists is { } known)
            {
                fileExists = known;
                fileLength = known ? probedLength : 0;
            }
            else
            {
                var file = new FileInfo(path);
                fileExists = file.Exists;
                fileLength = fileExists ? file.Length : 0;
            }

            _complete = currentFile && !_parseFailed && pending == 0 && fileExists && fileLength == consumed;
            return !fileExists || fileLength <= consumed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return true;
    }
}
