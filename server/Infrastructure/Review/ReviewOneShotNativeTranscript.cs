using System.Text;
using System.Text.Json;
using Antiphon.Server.Application.Interfaces;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>Collects the native file identified by this child's own startup event.</summary>
internal sealed class ReviewOneShotNativeTranscript(string profile, IReadOnlyDictionary<string, string?> environment,
    Func<Guid, string, Task> sink)
{
    private const int WindowBytes = 1024 * 1024;
    private readonly DateTime _started = DateTime.UtcNow;
    private Guid? _sessionId;

    internal void Observe(string line)
    {
        if (_sessionId is not null) return;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var type)
                || type.ValueKind != JsonValueKind.String)
                return;

            var key = type.GetString() switch { "system" => "session_id", "thread.started" => "thread_id", _ => null };
            if (key is not null && root.TryGetProperty(key, out var id) && id.ValueKind == JsonValueKind.String
                && id.TryGetGuid(out var sessionId))
                _sessionId = sessionId;
        }
        catch (JsonException) { }
    }

    internal async Task CollectAsync()
    {
        if (_sessionId is not { } id) return;
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var path = FindFile(id);
            if (path is null) return;
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            await ReadWindowAsync(0, length <= 2 * WindowBytes ? (int)length : WindowBytes, false);
            if (length > 2 * WindowBytes)
            {
                await sink(id, """{"type":"antiphon_native_gap","reason":"source truncated"}""");
                await ReadWindowAsync(length - WindowBytes, WindowBytes, true);
            }

            async Task ReadWindowAsync(long start, int count, bool skipFirst)
            {
                stream.Position = start;
                var data = new byte[count];
                var actual = await stream.ReadAtLeastAsync(data, count, throwOnEndOfStream: false, budget.Token);
                var lineStart = 0;
                for (var i = 0; i < actual; i++)
                {
                    if (data[i] != '\n') continue;
                    budget.Token.ThrowIfCancellationRequested();
                    var lineEnd = i > lineStart && data[i - 1] == '\r' ? i - 1 : i;
                    if (!skipFirst && lineEnd > lineStart)
                        await sink(id, Encoding.UTF8.GetString(data, lineStart, lineEnd - lineStart));
                    skipFirst = false;
                    lineStart = i + 1;
                }
            }
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or StackOverflowException))
        {
            // The native file is supplemental. Its absence or I/O must not change the CLI result.
        }
    }

    private string? FindFile(Guid id)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var claude = profile == ReviewCliProfiles.ClaudeCodeName;
        var root = claude
            ? Path.Combine(ConfigHome("CLAUDE_CONFIG_DIR", ".claude"), "projects")
            : Path.Combine(ConfigHome("CODEX_HOME", ".codex"), "sessions");
        if (!Directory.Exists(root)) return null;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = !claude,
            MaxRecursionDepth = 3,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        var pattern = claude ? $"{id:D}.jsonl" : $"rollout-*-{id:D}.jsonl";
        var files = claude
            ? Directory.EnumerateDirectories(root, "*", options).SelectMany(dir => Directory.EnumerateFiles(dir, pattern, options))
            : Directory.EnumerateFiles(root, pattern, options);
        return files.FirstOrDefault(path => File.GetLastWriteTimeUtc(path) >= _started.AddSeconds(-1));

        string ConfigHome(string key, string fallback)
        {
            var value = environment.TryGetValue(key, out var configured) ? configured : Environment.GetEnvironmentVariable(key);
            return string.IsNullOrWhiteSpace(value) ? Path.Combine(home, fallback) : value;
        }
    }
}
