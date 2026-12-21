#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>Owns the fixed native TRX pathname from before launch through child cleanup and terminal publication.</summary>
    internal sealed class ChunkAttempt : IDisposable
    {
        internal const string FileSuffix = ".chunk-attempt.json";
        internal const string LockSuffix = ".chunk-writer.lock";
        private static readonly Regex Stem = new("^[a-z][a-z0-9-]*-[A-Za-z0-9_-]+$");
        internal sealed record Seal(string LaunchId, string TrxDigest);

        private readonly FileStream lease;
        private readonly string path, trx;
        private readonly Dictionary<string, object> record;

        internal DateTime StartedAt { get; }

        private ChunkAttempt(FileStream lease, string path, string trx, Dictionary<string, object> record, DateTime startedAt)
        {
            this.lease = lease;
            this.path = path;
            this.trx = trx;
            this.record = record;
            StartedAt = startedAt;
        }

        internal static ChunkAttempt Begin(NightlyChunkContext context, string suite, string chunk)
        {
            var stem = suite + "-" + chunk;
            if (!Stem.IsMatch(stem)) throw new NightlyRefusal("chunk-writer-identity");
            var root = context.LogRoot;
            var path = Path.Combine(root, stem + FileSuffix);
            var lockPath = Path.Combine(root, stem + LockSuffix);
            var trx = Path.Combine(root, stem + ".trx");
            FileStream handle = null;
            try
            {
                CheckFile(lockPath);
                handle = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                var host = context.Host;
                var processes = host.Processes;
                var machine = processes.HostId();
                var boot = processes.BootId();
                var owned = host.Launcher is OwnedLauncher || host.Launcher is CustodyLauncher { UsesNativeJob: true };
                // A non-empty lease file records an earlier launch whose marker could not be
                // published. It takes precedence over any stale seal at the usual path.
                var marker = HistoryNodeIdentity.Read(path, HistoryNodeIdentity.ForceWindows);
                if (marker.Linked || marker.Unreadable) throw new NightlyRefusal("chunk-writer-unreadable");
                if (handle.Length != 0 || !marker.Missing && !marker.Directory)
                {
                    using var reader = new StreamReader(handle, leaveOpen: true);
                    var previous = ChunkEvidenceResolver.ParseJson(handle.Length != 0 ? reader.ReadToEnd() : File.ReadAllText(path));
                    if (!Binds(previous, context.InvocationId, context.Sha, context.Attempt, suite, chunk, Path.GetFileName(trx))
                        || !HasSeal(previous) && !Retired(previous, host, machine, boot))
                        throw new NightlyRefusal("chunk-writer-custody-unproven");
                }
                var baseline = Digest(trx);
                var startedAt = host.UtcNow;
                var record = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["version"] = 1, ["runId"] = context.InvocationId, ["sourceSha"] = context.Sha, ["attempt"] = context.Attempt,
                    ["suite"] = suite, ["chunk"] = chunk, ["launchId"] = Guid.NewGuid().ToString("N"),
                    ["startedAt"] = Stamp(startedAt), ["hostId"] = HostDigest(machine), ["bootId"] = boot,
                    ["pid"] = processes.CurrentPid, ["processStartedAt"] = processes.StartTimeUtc(processes.CurrentPid)?.ToString("o", CultureInfo.InvariantCulture),
                    ["privateJob"] = owned, ["trx"] = Path.GetFileName(trx), ["baselineDigest"] = baseline,
                };
                try
                {
                    Write(path, record);
                    if (handle.Length != 0) { handle.SetLength(0); handle.Flush(true); }
                }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException)
                {
                    // Keep the exclusive handle and durable custody, but never grant credit
                    // for this generation. The rest of the schedule can still run.
                    WriteFallback(handle, record);
                    path = null;
                }
                return new ChunkAttempt(handle, path, trx, record, startedAt);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is NightlyRefusal)
            {
                handle?.Dispose();
                throw new NightlyRefusal("chunk-writer-admission: " + exception.Message);
            }
            catch
            {
                handle?.Dispose();
                throw;
            }
        }

        internal Seal Complete(DateTime finish, string outcome)
        {
            try
            {
                if (path == null)
                {
                    record["finishedAt"] = Stamp(finish);
                    record["outcome"] = "incomplete";
                    record["trxDigest"] = "";
                    WriteFallback(lease, record);
                    return null;
                }
                var digest = Digest(trx);
                if (digest == (string)record["baselineDigest"]) digest = "";
                record["finishedAt"] = Stamp(finish);
                record["outcome"] = outcome;
                record["trxDigest"] = digest;
                Write(path, record);
                return new Seal((string)record["launchId"], digest);
            }
            catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException || exception is NightlyRefusal)
            {
                // The durable launch record remains open when a terminal write is unavailable.
                return null;
            }
        }

        internal static bool Binds(JsonElement marker, string run, string sha, string attempt, string suite, string chunk, string trx)
        {
            string Get(string field) => ChunkEvidenceResolver.Text(marker, field);
            return marker.ValueKind == JsonValueKind.Object && marker.TryGetProperty("version", out var version) && version.ValueKind == JsonValueKind.Number
                && version.TryGetInt32(out var number) && number == 1
                && Get("runId") == run && Get("sourceSha") == sha && Get("attempt") == attempt && Get("suite") == suite && Get("chunk") == chunk
                && Get("trx") == trx && Guid.TryParseExact(Get("launchId"), "N", out _) && ChunkEvidenceResolver.Time(marker, "startedAt").HasValue
                && marker.TryGetProperty("baselineDigest", out var baseline) && baseline.ValueKind == JsonValueKind.String
                && (Get("baselineDigest").Length == 0 || ChunkEvidenceResolver.IsDigest(Get("baselineDigest")));
        }

        internal static bool HasSeal(JsonElement marker)
        {
            var start = ChunkEvidenceResolver.Time(marker, "startedAt");
            var finish = ChunkEvidenceResolver.Time(marker, "finishedAt");
            var outcome = ChunkEvidenceResolver.Text(marker, "outcome");
            var digest = ChunkEvidenceResolver.Text(marker, "trxDigest");
            return finish >= start && outcome is "passed" or "failed" or "timeout" or "incomplete"
                && marker.TryGetProperty("trxDigest", out var field) && field.ValueKind == JsonValueKind.String
                && (digest.Length == 0 || ChunkEvidenceResolver.IsDigest(digest));
        }

        private static bool Retired(JsonElement previous, NightlyHost host, string machine, string boot)
        {
            if (string.IsNullOrEmpty(machine) || ChunkEvidenceResolver.Text(previous, "hostId") != HostDigest(machine)
                || !previous.TryGetProperty("privateJob", out var job) || job.ValueKind != JsonValueKind.True) return false;
            var oldBoot = ChunkEvidenceResolver.Text(previous, "bootId");
            if (oldBoot.Length > 0 && !string.IsNullOrEmpty(boot) && oldBoot != boot) return true;
            var owner = RcQualificationOwner.Observe(previous, host.Processes, RcQualificationOwner.ToleranceMilliseconds(host.Probe.Platform()));
            return owner.Status == "absent" || owner.Status == "reused";
        }

        private static string HostDigest(string machine) => string.IsNullOrEmpty(machine) ? "" : TestPhaseRecords.Sha256Text(machine);
        private static string Stamp(DateTime utc) => utc.ToString("o", CultureInfo.InvariantCulture);

        private static string Digest(string path)
        {
            CheckFile(path);
            return File.Exists(path) ? StoppedSeedFiles.Sha(path) : "";
        }

        private static void CheckFile(string path)
        {
            var kind = TestPhaseFiles.Kind(path, out _);
            if (kind != "regular" && kind != "missing") throw new NightlyRefusal("chunk-writer-unreadable");
        }

        private static void WriteFallback(FileStream handle, Dictionary<string, object> record)
        {
            handle.Position = 0;
            JsonSerializer.Serialize(handle, record);
            handle.SetLength(handle.Position);
            handle.Flush(true);
        }

        private static void Write(string path, Dictionary<string, object> record)
        {
            var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, record);
                    stream.Flush(true);
                }
                File.Move(tmp, path, true);
            }
            finally
            {
                try { File.Delete(tmp); }
                catch (Exception exception) when (exception is IOException || exception is UnauthorizedAccessException) { }
            }
        }

        internal static bool IsSidecar(string name) => name.EndsWith(LockSuffix, StringComparison.Ordinal)
            || name.EndsWith(FileSuffix, StringComparison.Ordinal)
            || name.EndsWith(".tmp", StringComparison.Ordinal) && name.Contains(FileSuffix + ".", StringComparison.Ordinal);

        public void Dispose() => lease.Dispose();
    }
}
