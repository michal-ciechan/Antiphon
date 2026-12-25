using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Antiphon.Server.Application.Review;
using Microsoft.AspNetCore.DataProtection;

namespace Antiphon.Server.Infrastructure.Review;

/// <summary>
/// The OIDC attempt envelope (CARD-2188 S2, D-4): six newline-separated fields under <see cref="OidcStateCookie.Purpose"/>,
/// time-limited to <see cref="Lifetime"/>. The GitHub state purpose does not open it, and it does not open a GitHub cookie.
/// </summary>
public sealed class OidcAttemptProtector : IOidcAttemptProtector
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);

    private readonly ITimeLimitedDataProtector _protector;
    private readonly TimeProvider _time;

    public OidcAttemptProtector(IDataProtectionProvider provider, TimeProvider time)
    {
        _protector = provider.CreateProtector(OidcStateCookie.Purpose).ToTimeLimitedDataProtector();
        _time = time;
    }

    public string Protect(OidcSignInAttempt attempt)
    {
        string[] fields = [attempt.State, attempt.Nonce, attempt.CodeVerifier, attempt.CodeChallenge, attempt.RedirectUri, attempt.ReturnPath];
        // The message names the rule, never a field value.
        if (fields.Any(f => string.IsNullOrEmpty(f) || f.AsSpan().IndexOfAny('\n', '\r') >= 0))
            throw new ArgumentException("An OIDC attempt field is empty or contains a line break.", nameof(attempt));
        return _protector.Protect(string.Join('\n', fields), _time.GetUtcNow() + Lifetime);
    }

    public OidcSignInAttempt? Unprotect(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
            return null;
        try
        {
            var text = _protector.Unprotect(payload, out var expiration);
            if (expiration <= _time.GetUtcNow())
                return null;
            var parts = text.Split('\n');
            if (parts.Length != 6 || parts.Any(string.IsNullOrEmpty))
                return null;
            return new OidcSignInAttempt(parts[0], parts[1], parts[2], parts[3], parts[4], parts[5]);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>
/// Consumed OIDC attempts (CARD-2188 S2, D-3): one lowercase SHA-256 hex line per consumed state in
/// <see cref="FileName"/>, in a directory S3 sets beside the sign-in key ring. An exclusive file lock makes the
/// absent-check and the append one critical section, across threads, store objects and processes, so a replay, an
/// overlapping callback or a restarted server is refused. Only the hash is written. Any I/O failure refuses.
/// </summary>
public sealed class OidcConsumedAttemptStore : IOidcAttemptConsumption
{
    public const string FileName = "oidc-consumed-attempts.txt";
    private static readonly TimeSpan LockWait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LockRetry = TimeSpan.FromMilliseconds(5);

    private readonly Action? _afterAbsent;
    private readonly Action? _onContended;

    public OidcConsumedAttemptStore(string directory)
        : this(directory, null, null) { }

    /// <param name="afterAbsent">Test hook: called after the hash was found absent and before it is appended.</param>
    /// <param name="onContended">Test hook: called each time the exclusive lock is held by another caller.</param>
    internal OidcConsumedAttemptStore(string directory, Action? afterAbsent, Action? onContended)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        Directory = directory;
        _afterAbsent = afterAbsent;
        _onContended = onContended;
    }

    public string Directory { get; }

    public string Path => System.IO.Path.Combine(Directory, FileName);

    public bool TryConsume(OidcSignInAttempt attempt)
    {
        if (string.IsNullOrEmpty(attempt.State))
            return false;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attempt.State))).ToLowerInvariant();
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            using var file = OpenExclusive();
            if (file is null)
                return false;

            var existing = new byte[file.Length];
            file.ReadExactly(existing);
            var text = Encoding.ASCII.GetString(existing);
            foreach (var line in text.Split('\n'))
                if (string.Equals(line.TrimEnd('\r'), hash, StringComparison.Ordinal))
                    return false;

            _afterAbsent?.Invoke();
            // A torn last line from an interrupted append still gets its own line ending.
            var append = (text.Length > 0 && !text.EndsWith('\n') ? "\n" : "") + hash + "\n";
            file.Seek(0, SeekOrigin.End);
            file.Write(Encoding.ASCII.GetBytes(append));
            file.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private FileStream? OpenExclusive()
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                return new FileStream(Path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException and not PathTooLongException)
            {
                _onContended?.Invoke();
                if (Stopwatch.GetElapsedTime(started) > LockWait)
                    return null;
                Thread.Sleep(LockRetry);
            }
        }
    }
}
