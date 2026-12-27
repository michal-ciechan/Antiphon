using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace Antiphon.Nightly
{
    internal sealed class DelegateWatch
    {
        private const int InvalidId = 2;
        private const int PollFailed = 3;
        private const int TimedOut = 4;
        private const int StateFailed = 5;
        private const int MaxAttempts = 3;
        private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(12);
        private static readonly TimeSpan MaxFileTimerInterval = TimeSpan.FromMilliseconds(int.MaxValue - 1);
        private static readonly Regex IdSeparators = new(@"[,\s]+", RegexOptions.CultureInvariant);
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        private static readonly HashSet<string> Active = new(StringComparer.Ordinal) { "Queued", "Dispatched", "Working" };
        private static readonly HashSet<string> Terminal = new(StringComparer.Ordinal) { "Blocked", "Succeeded", "Failed", "Canceled" };

        private readonly DelegateCliOptions _options;
        private readonly NightlyHost _host;
        private readonly IFileSystem _files;
        private readonly CancellableNightlyReportHttp _http;
        private readonly IReadOnlyDictionary<string, string> _headers;
        private readonly Func<StreamReader, CancellationToken, Task<string>> _readToEndAsync;
        private readonly Func<string, CancellationToken, IDisposable> _openLock;
        private readonly Dictionary<Guid, string> _current = new();
        private Dictionary<Guid, string> _saved = new();
        private readonly string _apiKey;
        private readonly string _until;
        private readonly TimeSpan? _timeout;
        private readonly TimeSpan? _heartbeat;
        private TimeSpan? _nextHeartbeat;
        private string _statePath;
        private long _started;
        private int _pollErrors;

        public DelegateWatch(DelegateCliOptions options, NightlyHost host, IFileSystem files, CancellableNightlyReportHttp http,
            IReadOnlyDictionary<string, string> headers, Func<StreamReader, CancellationToken, Task<string>> readToEndAsync = null,
            Func<string, CancellationToken, IDisposable> openLock = null)
        {
            _options = options;
            _host = host;
            _files = files;
            _http = http;
            _headers = headers;
            _readToEndAsync = readToEndAsync ?? ((reader, token) => reader.ReadToEndAsync(token));
            _openLock = openLock ?? OpenLockHandle;
            _apiKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(options.Api))).ToLowerInvariant();
            _until = options.Value("--until") ?? "all-terminal";
            _timeout = Minutes("--timeout-minutes");
            _heartbeat = Minutes("--heartbeat-minutes");
            _nextHeartbeat = _heartbeat;
        }

        public int Run(long started)
        {
            _started = started;
            try
            {
                var ids = ReadIds();
                if (Expired) return Timeout();
                if (!Uri.TryCreate(_options.Api, UriKind.Absolute, out var api) || api.Scheme is not ("http" or "https"))
                    throw new NightlyUsageException("ANTIPHON_API must be an absolute HTTP or HTTPS URL");
                var stateOption = _options.Value("--state-file");
                if (stateOption != null && string.IsNullOrWhiteSpace(stateOption))
                    throw new NightlyUsageException("--state-file requires a path");

                _statePath = stateOption == null ? DefaultStatePath() : ResolvePath(stateOption);
                // Keep a stable lock file so two watches cannot load the same checkpoint and race its replacement.
                using var lease = AcquireStateLock();
                string content;
                try { content = ReadInputFile(_statePath); }
                catch (FileNotFoundException) { content = null; }
                if (Expired) return Timeout();
                if (content != null)
                {
                    var state = JsonSerializer.Deserialize<SavedState>(content, Json);
                    if (state?.ApiKey != _apiKey || state.Tasks == null || state.Tasks.Values.Any(value => !KnownState(value)))
                        return Error(StateFailed, "invalid state file or state belongs to another API");
                    _saved = state.Tasks;
                }
                else
                {
                    Save();
                }

                if (Expired) return Timeout();
                var snapshots = new Dictionary<Guid, Snapshot>();
                var exit = 0;
                foreach (var id in ids)
                {
                    var (snapshot, failure) = Read(id, resolving: true);
                    if (failure == TimedOut) return Timeout();
                    exit = Math.Max(exit, failure);
                    if (snapshot != null) snapshots[snapshot.Id] = snapshot;
                }
                if (exit != 0) return exit;

                foreach (var snapshot in snapshots.Values) Observe(snapshot, first: true);

                while (!ReachedTerminal())
                {
                    Pause(PollInterval);
                    if (Expired) return Timeout();

                    foreach (var id in snapshots.Keys)
                    {
                        Heartbeat();
                        var (snapshot, failure) = Read(id.ToString("D"), resolving: false);
                        if (failure == TimedOut) return Timeout();
                        exit = Math.Max(exit, failure);
                        if (snapshot == null) continue;
                        Observe(snapshot, first: false);
                        if (_until == "any-terminal" && Terminal.Contains(snapshot.State)) return exit;
                    }
                    if (exit != 0) return exit;
                }
                return 0;
            }
            catch (OperationCanceledException)
            {
                return Timeout();
            }
            catch (NonRegularInputException)
            {
                return Error(StateFailed, "state file and lock must be regular files: " + _statePath);
            }
            catch (UnsupportedLockPlatformException ex)
            {
                return Error(StateFailed, ex.Message);
            }
            catch (JsonException)
            {
                return Error(StateFailed, "invalid state file");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                return Error(StateFailed, "cannot open, lock or write state file " + _statePath);
            }
        }

        private string[] ReadIds()
        {
            var ids = new List<string>();
            foreach (var arg in _options.WatchArguments)
                AddIds(ids, arg, "a positional argument");
            if (_options.Has("--ids-file"))
            {
                var input = _options.Value("--ids-file");
                if (string.IsNullOrWhiteSpace(input)) throw new NightlyUsageException("--ids-file requires a path");
                string content;
                try
                {
                    content = ReadInputFile(ResolvePath(input));
                }
                catch (NonRegularInputException)
                {
                    throw new NightlyUsageException("--ids-file must be a regular file: " + OneLine(input));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    throw new NightlyUsageException("cannot read --ids-file " + OneLine(input));
                }
                AddIds(ids, content, "--ids-file");
            }
            if (ids.Count == 0) throw new NightlyUsageException("pass one or more task IDs or --ids-file");
            var invalid = ids.Where(id => !Guid.TryParse(id, out _) && !(id.Length == 8 && id.All(Uri.IsHexDigit))).ToArray();
            if (invalid.Length > 0)
                throw new NightlyUsageException("malformed task ID(s): " + string.Join(", ", invalid.Select(id => OneLine(id))) + " (expected 8 hex digits or a GUID)");
            return ids.Select(id => Guid.TryParse(id, out var full) ? full.ToString("D") : id.ToLowerInvariant()).Distinct().ToArray();
        }

        private string ReadInputFile(string path) => RunFileOperation(token => ReadOpenedInputAsync(path, token));

        private IDisposable AcquireStateLock()
        {
            var delayMilliseconds = 50;
            while (true)
            {
                try
                {
                    return RunFileOperation(token => Task.FromResult(OpenStateLock(token)), lease => lease.Dispose());
                }
                catch (StateLockBusyException) when (_timeout.HasValue)
                {
                    Pause(TimeSpan.FromMilliseconds(delayMilliseconds));
                    delayMilliseconds = Math.Min(500, delayMilliseconds * 2);
                }
            }
        }

        private IDisposable OpenStateLock(CancellationToken token)
        {
            var path = _statePath + ".lock";
            _files.Directory.CreateDirectory(_files.Path.GetDirectoryName(_statePath));
            token.ThrowIfCancellationRequested();
            if (IsSpecialLock(path)) throw new NonRegularInputException();
            return _openLock(path, token);
        }

        internal static IDisposable OpenLockHandle(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (OperatingSystem.IsWindows()) return OpenWindowsLock(path);
            var architecture = RuntimeInformation.ProcessArchitecture.ToString();
            var mac = OperatingSystem.IsMacOS();
            if (!mac && !OperatingSystem.IsLinux()) throw new UnsupportedLockPlatformException("this OS", architecture);
            return OpenPosixLock(path, mac ? OSPlatform.OSX : OSPlatform.Linux, architecture, token);
        }

        private static SafeFileHandle OpenWindowsLock(string path)
        {
            const uint readWrite = 0xc0000000; // GENERIC_READ | GENERIC_WRITE
            const uint openAlways = 4;
            const uint openReparsePoint = 0x00200000;
            const int sharingViolation = 32;
            if (path.Length >= 260 && !path.StartsWith(@"\\?\", StringComparison.Ordinal)
                && !path.StartsWith(@"\\.\", StringComparison.Ordinal))
                path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

            var handle = CreateFile(path, readWrite, FileShare.None, IntPtr.Zero, openAlways, openReparsePoint, IntPtr.Zero);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                handle.Dispose();
                if (error == sharingViolation) throw new StateLockBusyException();
                throw new IOException("cannot open lock file", error);
            }

            try
            {
                RequireRegularHandle(handle, lockFile: true);
                return handle;
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        internal static int? PosixLockNoFollowFlag(OSPlatform platform, string architecture)
        {
            if (platform == OSPlatform.Linux)
            {
                return architecture switch
                {
                    nameof(Architecture.X64) => 0x20000, // Linux UAPI include/uapi/asm-generic/fcntl.h (x86).
                    nameof(Architecture.Arm64) => 0x8000, // Linux UAPI arch/arm64/include/uapi/asm/fcntl.h.
                    _ => null,
                };
            }

            if (platform == OSPlatform.OSX && architecture is nameof(Architecture.X64) or nameof(Architecture.Arm64))
                return 0x100; // Darwin XNU bsd/sys/fcntl.h.

            return null;
        }

        internal static IDisposable OpenPosixLock(string path, OSPlatform platform, string architecture, CancellationToken token)
        {
            const int readWrite = 2;
            const int alreadyExists = 17;
            const int exclusiveNonBlocking = 2 | 4; // LOCK_EX | LOCK_NB
            const int macLockFlags = 0x4 | 0x20000 | 0x01000000; // O_NONBLOCK | O_NOCTTY | O_CLOEXEC
            var mac = platform == OSPlatform.OSX;
            var noFollow = PosixLockNoFollowFlag(platform, architecture)
                ?? throw new UnsupportedLockPlatformException(platform.ToString(), architecture);
            var flags = readWrite | noFollow | (mac ? macLockFlags : LinuxNonBlockingCloseOnExec | 0x100); // Linux O_NOCTTY = 0x100
            var wouldBlock = mac ? 35 : 11;
            var symlinkLoop = mac ? 62 : 40; // ELOOP
            var handle = OpenExistingPosixLock(path, flags, symlinkLoop);
            if (handle == null)
            {
                token.ThrowIfCancellationRequested();
                // CreateNew uses O_CREAT | O_EXCL, which also refuses a link installed after the open above.
                try { handle = File.OpenHandle(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None); }
                catch (IOException ex) when (ex.HResult == alreadyExists)
                {
                    handle = OpenExistingPosixLock(path, flags, symlinkLoop)
                        ?? throw new IOException("lock file disappeared during open");
                }
                catch (IOException ex) when (ex.HResult == wouldBlock) { throw new StateLockBusyException(); }
            }

            try
            {
                if (mac) RequireRegularMacLock(handle);
                else RequireRegularHandle(handle);
                if (Flock(handle, exclusiveNonBlocking) != 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == wouldBlock) throw new StateLockBusyException();
                    throw new IOException("cannot acquire lock file", error);
                }
                return new PosixLockLease(handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }

        private static SafeFileHandle OpenExistingPosixLock(string path, int flags, int symlinkLoop)
        {
            var fd = Open(path, flags);
            if (fd >= 0) return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            var error = Marshal.GetLastPInvokeError();
            if (error == PosixPathMissing) return null;
            if (error == symlinkLoop) throw new NonRegularInputException();
            throw new IOException("cannot open lock file", error);
        }

        private T RunFileOperation<T>(Func<CancellationToken, Task<T>> start, Action<T> release = null)
        {
            if (_timeout == null) return start(CancellationToken.None).GetAwaiter().GetResult();

            var cancellation = new CancellationTokenSource();
            var token = cancellation.Token;
            Task<T> operation = null;
            var delivered = false;
            try
            {
                while (true)
                {
                    var remaining = _timeout.Value - Elapsed;
                    if (remaining <= TimeSpan.Zero) throw new OperationCanceledException();

                    // Cap each timer interval while keeping the original watch deadline.
                    using var wake = new CancellationTokenSource(
                        remaining < MaxFileTimerInterval ? remaining : MaxFileTimerInterval, _host.Clock);
                    if (Expired) throw new OperationCanceledException();
                    operation ??= Task.Run(() => start(token), token);
                    try
                    {
                        var result = operation.WaitAsync(wake.Token).GetAwaiter().GetResult();
                        if (Expired) throw new OperationCanceledException();
                        delivered = true;
                        return result;
                    }
                    catch (OperationCanceledException ex) when (ex.CancellationToken == wake.Token)
                    {
                        // Recheck elapsed time before rearming; the timer may cover only part of the deadline.
                    }
                }
            }
            finally
            {
                if (delivered || operation == null)
                    cancellation.Dispose();
                else
                    _ = FinishAbandonedFileOperationAsync(operation, cancellation, release);
            }
        }

        private static async Task FinishAbandonedFileOperationAsync<T>(Task<T> operation, CancellationTokenSource cancellation,
            Action<T> release)
        {
            using (cancellation)
            {
                // Native opens can outlive cancellation. The worker still owns its handle, and a
                // successful late result must be disposed without holding up the watch.
                try { await Task.WhenAll(operation, cancellation.CancelAsync()).ConfigureAwait(ConfigureAwaitOptions.ForceYielding); }
                catch (Exception) { } // The watch already propagated the failure or timeout.
                if (operation.IsCompletedSuccessfully)
                    release?.Invoke(operation.Result);
            }
        }

        private async Task<string> ReadOpenedInputAsync(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var handle = OperatingSystem.IsLinux()
                ? OpenLinuxInput(path)
                : File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.Asynchronous);
            RequireRegularHandle(handle);
            using var stream = new FileStream(handle, FileAccess.Read);
            if (!stream.CanSeek) throw new NonRegularInputException();
            using var reader = new StreamReader(stream);
            return await _readToEndAsync(reader, token).ConfigureAwait(false);
        }

        private static SafeFileHandle OpenLinuxInput(string path)
        {
            var fd = Open(path, LinuxNonBlockingCloseOnExec);
            if (fd < 0)
            {
                if (Marshal.GetLastPInvokeError() == PosixPathMissing) throw new FileNotFoundException(null, path);
                throw new IOException("cannot open input file");
            }

            return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        }

        private static void RequireRegularHandle(SafeFileHandle handle, bool lockFile = false)
        {
            if (OperatingSystem.IsLinux())
            {
                const int emptyPath = 0x1000;
                if (Statx(handle.DangerousGetHandle().ToInt32(), "", emptyPath, LinuxTypeMask, out var stat) != 0)
                    throw new IOException("cannot determine opened file type");
                if (!IsRegularLinuxFile(stat)) throw new NonRegularInputException();
            }
            else if (OperatingSystem.IsWindows())
            {
                var disallowed = FileAttributes.Directory | FileAttributes.Device;
                if (lockFile) disallowed |= FileAttributes.ReparsePoint;
                if (GetFileType(handle) != WindowsDiskFile || (File.GetAttributes(handle) & disallowed) != 0)
                    throw new NonRegularInputException();
            }
        }

        private static void RequireRegularMacLock(SafeFileHandle handle)
        {
            // Darwin's 64-bit inode ABI has an explicit symbol suffix on Intel.
            var result = RuntimeInformation.ProcessArchitecture == Architecture.X64
                ? MacFstatX64(handle, out var stat)
                : MacFstat(handle, out stat);
            if (result != 0) throw new IOException("cannot determine opened file type");
            if ((stat.Mode & UnixModeTypeMask) != UnixRegularFile) throw new NonRegularInputException();
        }

        private sealed class PosixLockLease(SafeFileHandle handle) : IDisposable
        {
            // flock belongs to the open file description, and a child the host forks during the watch keeps a
            // copy of it until it execs. close() alone would leave the lock to that copy (CARD-2726).
            public void Dispose()
            {
                if (handle.IsClosed) return;
                Flock(handle, 8); // LOCK_UN
                handle.Dispose();
            }
        }

        private sealed class NonRegularInputException : IOException { }
        private sealed class StateLockBusyException : IOException { }
        private sealed class UnsupportedLockPlatformException(string platform, string architecture)
            : PlatformNotSupportedException($"cannot open state lock on {platform} architecture {architecture}") { }

        private const int PosixPathMissing = 2;
        private const int LinuxNonBlockingCloseOnExec = 0x800 | 0x80000;
        private const uint LinuxTypeMask = 1;
        private const int UnixModeTypeMask = 0xf000;
        private const int UnixRegularFile = 0x8000;
        private const int UnixSymlink = 0xa000;
        private const uint WindowsDiskFile = 1;

        private static bool IsRegularLinuxFile(LinuxStatx stat) =>
            (stat.Mask & LinuxTypeMask) != 0 && (stat.Mode & UnixModeTypeMask) == UnixRegularFile;

        private bool IsSpecialLock(string path)
        {
            if (OperatingSystem.IsLinux())
            {
                const int currentDirectory = -100;
                const int symlinkNoFollow = 0x100;
                // Avoid opening known devices. The no-follow open handles links and the handle check covers replacements.
                if (Statx(currentDirectory, path, symlinkNoFollow, LinuxTypeMask, out var stat) == 0)
                    return (stat.Mask & LinuxTypeMask) == 0 || (stat.Mode & UnixModeTypeMask) is not (UnixRegularFile or UnixSymlink);
                if (Marshal.GetLastPInvokeError() == PosixPathMissing) return false;
                throw new IOException("cannot determine lock file type");
            }

            try
            {
                return (_files.File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.Device)) != 0;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
        }

        [StructLayout(LayoutKind.Explicit, Size = 256)]
        private struct LinuxStatx
        {
            [FieldOffset(0)] public uint Mask;
            [FieldOffset(28)] public ushort Mode;
        }

        [StructLayout(LayoutKind.Explicit, Size = 144)]
        private struct MacStat
        {
            [FieldOffset(4)] public ushort Mode;
        }

        [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
        private static extern int Statx(int fd, string path, int flags, uint mask, out LinuxStatx stat);

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int Open(string path, int flags);

        [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
        private static extern int Flock(SafeFileHandle handle, int operation);

        [DllImport("libc", EntryPoint = "fstat")]
        private static extern int MacFstat(SafeFileHandle handle, out MacStat stat);

        [DllImport("libc", EntryPoint = "fstat$INODE64")]
        private static extern int MacFstatX64(SafeFileHandle handle, out MacStat stat);

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security,
            uint disposition, uint flags, IntPtr template);

        [DllImport("kernel32.dll")]
        private static extern uint GetFileType(SafeFileHandle file);

        private static void AddIds(List<string> ids, string input, string source)
        {
            if (Guid.TryParse(input, out var full))
            {
                ids.Add(full.ToString("D"));
                return;
            }
            var parts = IdSeparators.Split(input).Where(id => id.Length != 0).ToArray();
            if (parts.Length == 0) throw new NightlyUsageException(source + " contains no task IDs");
            ids.AddRange(parts);
        }

        private (Snapshot Snapshot, int Exit) Read(string id, bool resolving)
        {
            for (var attempt = 1; ; attempt++)
            {
                if (Expired) return (null, TimedOut);

                var (answer, problem) = Request(id);
                if (Expired) return (null, TimedOut);
                var status = answer?.Status ?? 0;
                if (resolving && status is 404 or 409)
                {
                    var reason = status == 404 ? "unknown task ID" : "ambiguous task ID; use the full GUID";
                    return (null, Error(InvalidId, reason, id));
                }

                var retryable = status is 0 or 408 or 429 or >= 500;
                if (OperatorApi.Succeeded(answer))
                {
                    var snapshot = ParseSnapshot(answer.Body, id);
                    if (snapshot != null) return (snapshot, 0);
                    retryable = true;
                    problem = string.IsNullOrWhiteSpace(answer.Body) ? "empty status response" : "unparsable or mismatched task status";
                }

                _pollErrors++;
                problem ??= "HTTP " + status.ToString(CultureInfo.InvariantCulture);
                var retry = retryable && attempt < MaxAttempts;
                Emit(new WatchEvent("POLLERR", Id: id, Reason: problem, Attempt: attempt, PollErrors: _pollErrors, Retrying: retry),
                    $"POLLERR {id} {problem} attempt={attempt}/{MaxAttempts} pollErrors={_pollErrors}" + (retry ? " retrying" : ""));
                if (!retry) return (null, PollFailed);
                Pause(TimeSpan.FromSeconds(1 << attempt));
            }
        }

        private (NightlyReportHttpResponse Answer, string Problem) Request(string id)
        {
            var remaining = _timeout - Elapsed;
            using var deadline = new CancellationTokenSource(remaining < RequestTimeout
                ? TimeSpan.FromTicks(Math.Max(0, remaining.Value.Ticks))
                : RequestTimeout);
            try
            {
                return (_http("GET", _options.Api + "/api/agent-tasks/" + id + "/watch", _headers, null, deadline.Token), null);
            }
            catch (OperationCanceledException)
            {
                return (null, "HTTP request timed out");
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
            {
                return (null, "HTTP request failed");
            }
        }

        private static Snapshot ParseSnapshot(string body, string id)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;

            JsonDocument document;
            try { document = JsonDocument.Parse(body); }
            catch (JsonException) { return null; }
            using (document)
            {
                var task = document.RootElement;
                var summary = Property(task, "summary");
                var state = String(summary, "status");
                var role = String(summary, "role");
                var title = String(summary, "title");
                if (!Guid.TryParseExact(String(summary, "id"), "D", out var resolved)
                    || !resolved.ToString("D").StartsWith(id, StringComparison.Ordinal)
                    || !KnownState(state) || string.IsNullOrEmpty(role) || !role.All(char.IsAsciiLetter) || title == null)
                    return null;

                var snapshot = new Snapshot(resolved, state, role, OneLine(title, 100), null, null, null);
                // Administrative cancellation writes a state transition and keeps any earlier report on the row.
                if (!Terminal.Contains(state) || state == "Canceled") return snapshot;
                snapshot = snapshot with { UndeliveredRefinements = Integer(summary, "undeliveredRefinements") };

                // Only the server's report-producing settlement can attest to these fields.
                if (Integer(task, "verdictAttempt") is not int attempt || attempt != Integer(summary, "attempt"))
                    return snapshot with { Next = "unknown", PushedSha = PushedSha(task, summary) };

                var parsedStage = String(task, "nextStage");
                var next = parsedStage switch
                {
                    "TestDesign" => "test-design",
                    "Investigate" or "Plan" or "Code" or "Mutation" or "Review" or "Land" or "Decide" or "None" =>
                        parsedStage.ToLowerInvariant(),
                    _ => "unknown",
                };
                var report = String(summary, "reportEvidence") switch
                {
                    "Marked" => "marked",
                    "UnmarkedAfterNudge" or "QuestionHeuristic" or "FinalMessageMissing" or "UnmarkedWaiting" => "unmarked",
                    "Exempt" => "exempt",
                    _ => null,
                };
                return snapshot with { Next = next, Report = report, PushedSha = PushedSha(task, summary) };
            }
        }

        private static string PushedSha(JsonElement task, JsonElement summary)
        {
            var evidence = Property(task, "progressEvidence");
            var sync = Property(evidence, "remoteSync");
            // A task may be retried. A previous attempt's sync receipt cannot endorse this one.
            var attempt = Property(summary, "attempt");
            if (attempt.ValueKind == JsonValueKind.Number && attempt.TryGetInt32(out var attemptNumber)
                && Property(sync, "attempt") is { ValueKind: JsonValueKind.Number } syncAttempt
                && syncAttempt.TryGetInt32(out var syncNumber) && attemptNumber == syncNumber)
            {
                var sha = String(sync, "state") switch
                {
                    "Synchronized" => String(sync, "confirmedSha"),
                    "Pending" => String(sync, "observedSha"),
                    _ => null,
                };
                if (FullSha(sha)) return sha.ToLowerInvariant();
            }
            return null;
        }

        private void Observe(Snapshot snapshot, bool first)
        {
            var saved = _saved.GetValueOrDefault(snapshot.Id);
            _current[snapshot.Id] = snapshot.State;
            if (!first && saved == snapshot.State) return;

            var previous = saved == snapshot.State ? null : saved;
            var kind = !first ? "CHANGED" : previous != null ? "CHANGED-SINCE-LAST-WATCH" : "FIRST";
            var transition = previous == null ? snapshot.State : previous + " -> " + snapshot.State;
            var id = snapshot.Id.ToString("D");
            var text = $"{kind} {id} {transition} {snapshot.Role} title={JsonSerializer.Serialize(snapshot.Title)}";
            if (snapshot.Next != null) text += " next=" + snapshot.Next;
            if (snapshot.UndeliveredRefinements > 0) text += " (stale-brief)";
            if (snapshot.Report != null) text += " report=" + snapshot.Report;
            if (snapshot.PushedSha != null) text += " pushed-sha=" + snapshot.PushedSha;
            Emit(new WatchEvent(kind, id, snapshot.State, previous, snapshot.Role,
                snapshot.Title, snapshot.Next, snapshot.Report, snapshot.PushedSha,
                UndeliveredRefinements: snapshot.UndeliveredRefinements), text);

            // Output first. If killed between the flush and the replace, a restart can repeat
            // the transition instead of silently advancing past a line the caller never saw.
            if (saved == snapshot.State) return;
            _saved[snapshot.Id] = snapshot.State;
            Save();
        }

        private void Save()
        {
            var temp = _statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            var stream = _files.FileStream.New(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                using (stream) JsonSerializer.Serialize(stream, new SavedState(_apiKey, _saved), Json);
                _files.File.Move(temp, _statePath, overwrite: true);
            }
            finally
            {
                _files.File.Delete(temp);
            }
        }

        private void Heartbeat()
        {
            if (_nextHeartbeat == null || Elapsed < _nextHeartbeat) return;
            _nextHeartbeat = Elapsed + _heartbeat;
            var states = _current.ToDictionary(task => task.Key.ToString("D"), task => task.Value);
            Emit(new WatchEvent("HEARTBEAT", PollErrors: _pollErrors, States: states),
                "HEARTBEAT " + string.Join(" ", states.Select(task => task.Key + "=" + task.Value)) + " pollErrors=" + _pollErrors);
        }

        private TimeSpan Elapsed => _host.Clock.GetElapsedTime(_started);
        private bool Expired => Elapsed >= _timeout;

        private void Pause(TimeSpan delay)
        {
            var remaining = _timeout - Elapsed;
            if (remaining <= TimeSpan.Zero) return;
            _host.Sleep(remaining < delay ? remaining.Value : delay);
            if (_current.Count > 0 && !Expired) Heartbeat();
        }

        private bool ReachedTerminal() => _until switch
        {
            "any-terminal" => _current.Values.Any(Terminal.Contains),
            "all-terminal" => _current.Values.All(Terminal.Contains),
            _ => false,
        };

        private int Timeout() => Error(TimedOut, "watch timeout expired");

        private int Error(int code, string reason, string id = null)
        {
            var safe = OneLine(reason);
            Emit(new WatchEvent("ERROR", Id: id, Reason: safe, PollErrors: _pollErrors, ExitCode: code),
                "ERROR " + (id == null ? "" : id + " ") + safe + " pollErrors=" + _pollErrors);
            return code;
        }

        private void Emit(WatchEvent entry, string text)
        {
            _host.Out.WriteLine(_options.Switch("--json") ? JsonSerializer.Serialize(entry, Json) : text);
            _host.Out.Flush();
        }

        private TimeSpan? Minutes(string flag)
        {
            var value = _options.Value(flag);
            if (value == null) return null;
            if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var minutes) || minutes <= 0)
                throw new NightlyUsageException(flag + " must be a positive whole number of minutes");
            return TimeSpan.FromMinutes(minutes);
        }

        private string DefaultStatePath()
        {
            var xdgState = _host.Variables("XDG_STATE_HOME");
            if (!string.IsNullOrEmpty(xdgState) && _files.Path.IsPathFullyQualified(xdgState))
                return _files.Path.Combine(xdgState, "Antiphon", "delegate-watch-" + _apiKey + ".json");
            var localData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var root = string.IsNullOrEmpty(localData) ? ResolvePath(".antiphon") : _files.Path.Combine(localData, "Antiphon");
            return _files.Path.Combine(root, "state", "delegate-watch-" + _apiKey + ".json");
        }

        private string ResolvePath(string path) => _files.Path.GetFullPath(path, _options.Environment.WorkingDirectory);

        private static bool KnownState(string value) => Active.Contains(value) || Terminal.Contains(value);
        private static bool FullSha(string value) => value?.Length is 40 or 64 && value.All(Uri.IsHexDigit);
        private static JsonElement Property(JsonElement value, string name) =>
            value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var field) ? field : default;
        private static string String(JsonElement value, string name) =>
            Property(value, name) is { ValueKind: JsonValueKind.String } field ? field.GetString() : null;
        private static int? Integer(JsonElement value, string name) =>
            Property(value, name) is { ValueKind: JsonValueKind.Number } field && field.TryGetInt32(out var number) ? number : null;

        private static string OneLine(string text, int max = 300)
        {
            var clean = string.Concat(text.Select(c => char.IsWhiteSpace(c) || char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? ' ' : c)).Trim();
            if (clean.Length <= max) return clean;
            var length = char.IsHighSurrogate(clean[max - 1]) ? max - 1 : max;
            return clean[..length] + "...";
        }

        private sealed record SavedState(string ApiKey, Dictionary<Guid, string> Tasks);
        private sealed record Snapshot(Guid Id, string State, string Role, string Title, string Next, string Report,
            string PushedSha, int? UndeliveredRefinements = null);
        private sealed record WatchEvent(string Event, string Id = null, string State = null, string PreviousState = null,
            string Role = null, string Title = null, string Next = null, string Report = null, string PushedSha = null,
            string Reason = null, int? Attempt = null, int? PollErrors = null, bool? Retrying = null,
            Dictionary<string, string> States = null, int? ExitCode = null, int? UndeliveredRefinements = null);
    }
}
