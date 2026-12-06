// Immutable observer evidence owned by one qualification launch per run/attempt/scope.
#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using static Antiphon.Nightly.RcQualificationRecords;

namespace Antiphon.Nightly
{
    internal sealed record WatchQualKey(string RunId, string? Attempt, string Scope, string? Suite = null, string? Chunk = null)
    {
        internal const string DirectoryName = ".watch-qual-verdicts";
        internal static readonly Regex RunName = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z", RegexOptions.CultureInvariant);
        internal static readonly Regex SuiteName = new(@"\A[a-z0-9][a-z0-9-]{0,40}\z", RegexOptions.CultureInvariant);
        internal static readonly Regex ChunkName = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,200}\z", RegexOptions.CultureInvariant);

        internal bool Valid => RunName.IsMatch(RunId) && NormalizeAttempt(Attempt) != null
            && (Scope == "run" && Suite == null && Chunk == null
                || Scope == "chunk" && Suite != null && SuiteName.IsMatch(Suite) && Chunk != null && ChunkName.IsMatch(Chunk));

        internal string PathStem(IFileSystem files, string root)
        {
            var tuple = string.Join('\0', RunId, Attempt, Scope, Suite, Chunk);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(tuple))).ToLowerInvariant();
            return files.Path.Combine(root, DirectoryName, hash);
        }

        internal static string? NormalizeAttempt(string? text) =>
            int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0
               && value.ToString(CultureInfo.InvariantCulture) == text ? text : null;

        internal static string? ReadAttempt(JsonElement? value) => value?.ValueKind switch
        {
            JsonValueKind.String => NormalizeAttempt(value.Value.GetString()),
            JsonValueKind.Number => NormalizeAttempt(value.Value.GetRawText()),
            _ => null,
        };

        // Optional identity fields can constrain the decision. An explicitly null field also constrains it.
        internal bool Matches(JsonElement? record, bool requireRun = true, bool requireAttempt = true)
        {
            if (Attempt == null || record?.ValueKind != JsonValueKind.Object) return false;
            var run = Member(record, "runId");
            var selection = Member(record, "selection");
            var selectedRun = Member(selection, "runId");
            var top = Member(record, "attempt");
            var selected = Member(selection, "attempt");
            return (run == null ? !requireRun : Str(run) == RunId)
                && (selection == null || selection.Value.ValueKind is JsonValueKind.Null or JsonValueKind.Object)
                && (selectedRun == null || Str(selectedRun) == RunId)
                && (top != null || selected != null || !requireAttempt)
                && (top == null || ReadAttempt(top) == Attempt)
                && (selected == null || ReadAttempt(selected) == Attempt);
        }
    }

    internal enum WatchQualDisposition
    {
        Passed, ApprovedSkip, CompletedCommand, Failed, Unverified, Completed, Aborted,
    }

    internal sealed record WatchQualVerdict(WatchQualDisposition Disposition, string Reason, int? ExitCode = null,
        string? TrxSha256 = null, string? LogDir = null, int? WrapperExit = null, bool? TestsPassed = null, bool? CoverageComplete = null,
        string? Nonce = null, string? LaunchGeneration = null, string? ClientSha256 = null,
        string? ScheduleSha256 = null, string? ChunkReceiptsSha256 = null, string? ChunkArtifactsSha256 = null)
    {
        internal const string Format = "antiphon-watch-qual-verdict-v3";
        internal const string NonceVariable = "ANTIPHON_WATCH_QUAL_LAUNCH_NONCE";
        private static readonly Regex ReasonCode = new(@"\A[A-Za-z0-9][A-Za-z0-9._:/-]{0,159}\z", RegexOptions.CultureInvariant);

        internal static string BoundedReason(string? text, string fallback)
        {
            var token = text?.Split(' ', 2)[0];
            return token != null && ReasonCode.IsMatch(token) ? token : fallback;
        }

        internal static int? Integer(JsonElement? value) =>
            value is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var parsed) ? parsed : null;

        internal static bool? Boolean(JsonElement? value) => IsBool(value) ? value!.Value.GetBoolean() : null;

        internal static bool IsDigest(string? text) => text is { Length: 64 } && text.All(char.IsAsciiHexDigit);

        internal static string? CanonicalDirectory(IFileSystem files, string? path) =>
            !string.IsNullOrEmpty(path) && files.Path.IsPathFullyQualified(path)
                ? files.Path.TrimEndingDirectorySeparator(files.Path.GetFullPath(path)) : null;

        internal static string? LaunchNonce(NightlyHost? host)
        {
            var nonce = host?.Variables(NonceVariable);
            return Guid.TryParseExact(nonce, "N", out _) ? nonce : null;
        }

        internal static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        internal static string? FileDigest(IFileSystem files, string path)
        {
            var before = WatchQualRunFiles.StampIfPresent(files, path);
            if (before == null) return null;
            using var stream = OpenSharedRead(files, path);
            var digest = Convert.ToHexString(SHA256.HashData(stream));
            if (WatchQualRunFiles.StampIfPresent(files, path) != before)
                throw new InvalidDataException(path + ": artifact changed while it was being read.");
            return digest;
        }

        private static bool UtcTimestamp(string? text) =>
            text != null && (text.EndsWith("Z", StringComparison.Ordinal) || text.EndsWith("+00:00", StringComparison.Ordinal))
            && DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time) && time.Offset == TimeSpan.Zero;

        internal static WatchQualVerdict? Parse(WatchQualKey key, JsonElement record, string? claimNonce)
        {
            if (Str(Member(record, "format")) != Format || !key.Matches(record)
                || Member(record, "attempt") == null || Member(record, "selection") != null
                || Str(Member(record, "scope")) != key.Scope
                || !Guid.TryParseExact(claimNonce, "N", out _) || Str(Member(record, "nonce")) != claimNonce
                || !UtcTimestamp(Str(Member(record, "terminalAtUtc")))
                || Str(Member(record, "reason")) is not { } reason || !ReasonCode.IsMatch(reason))
                return null;
            var exitField = Member(record, "exitCode");
            var digestField = Member(record, "trxSha256");
            var exit = Integer(exitField);
            var digest = Str(digestField);
            if ((exitField != null && exit == null) || (digestField != null && !IsDigest(digest))) return null;

            var disposition = Str(Member(record, "disposition"));
            var launchField = Member(record, "launchGeneration");
            var launchGeneration = Str(launchField);
            var clientField = Member(record, "clientSha256");
            var clientDigest = Str(clientField);
            var scheduleField = Member(record, "scheduleSha256");
            var receiptsField = Member(record, "chunkReceiptsSha256");
            var artifactsField = Member(record, "chunkArtifactsSha256");
            if (key.Scope == "chunk")
            {
                if (Str(Member(record, "suite")) != key.Suite || Str(Member(record, "chunk")) != key.Chunk
                    || Member(record, "wrapperExit") != null || Member(record, "logDir") != null
                    || Member(record, "testsPassed") != null || Member(record, "coverageComplete") != null
                    || scheduleField != null || receiptsField != null || artifactsField != null
                    || launchField != null && !Guid.TryParseExact(launchGeneration, "N", out _)
                    || clientField != null && (key.Suite != "client" || !IsDigest(clientDigest)))
                    return null;
                var command = key.Chunk == "all" && key.Suite is "client" or "scripts";
                WatchQualVerdict? chunkVerdict = disposition switch
                {
                    "passed" when !command && exit == 0 && digest != null => new(WatchQualDisposition.Passed, reason, exit, digest),
                    "approved-skip" when !command && exit is 0 or 8 && digest != null => new(WatchQualDisposition.ApprovedSkip, reason, exit, digest),
                    "completed-command" when command && exit == 0 && digest == null && (key.Suite != "client" || clientDigest != null) =>
                        new(WatchQualDisposition.CompletedCommand, reason, exit, ClientSha256: clientDigest),
                    "failed" => new(WatchQualDisposition.Failed, reason, exit, digest),
                    "unverified" => new(WatchQualDisposition.Unverified, reason, exit, digest),
                    _ => null,
                };
                return chunkVerdict == null ? null : chunkVerdict with { Nonce = claimNonce, LaunchGeneration = launchGeneration };
            }

            if (Member(record, "suite") != null || Member(record, "chunk") != null || digestField != null
                || clientField != null || launchField != null) return null;
            var logField = Member(record, "logDir");
            var wrapperField = Member(record, "wrapperExit");
            var testsField = Member(record, "testsPassed");
            var coverageField = Member(record, "coverageComplete");
            var logDir = Str(logField);
            var wrapper = Integer(wrapperField);
            var tests = Boolean(testsField);
            var coverage = Boolean(coverageField);
            if ((logField != null && string.IsNullOrEmpty(logDir)) || (wrapperField != null && wrapper == null)
                || (testsField != null && tests == null) || (coverageField != null && coverage == null)) return null;
            var scheduleDigest = Str(scheduleField);
            var receiptsDigest = Str(receiptsField);
            var artifactsDigest = Str(artifactsField);
            if (disposition is "completed" or "aborted"
                && (!IsDigest(scheduleDigest) || !IsDigest(receiptsDigest) || !IsDigest(artifactsDigest)))
                return null;
            WatchQualVerdict? runVerdict = disposition switch
            {
                "completed" when logDir != null && wrapper != null && exit != null && tests != null && coverage != null =>
                    new(WatchQualDisposition.Completed, reason, exit, LogDir: logDir, WrapperExit: wrapper, TestsPassed: tests, CoverageComplete: coverage),
                "aborted" when logDir != null && wrapper != null && exit != null && reason.StartsWith("repository-invariant-", StringComparison.Ordinal) =>
                    new(WatchQualDisposition.Aborted, reason, exit, LogDir: logDir, WrapperExit: wrapper),
                "unverified" => new(WatchQualDisposition.Unverified, reason, exit, LogDir: logDir, WrapperExit: wrapper),
                _ => null,
            };
            return runVerdict == null ? null : runVerdict with
            {
                Nonce = claimNonce, ScheduleSha256 = scheduleDigest, ChunkReceiptsSha256 = receiptsDigest,
                ChunkArtifactsSha256 = artifactsDigest,
            };
        }

        internal static WatchQualVerdict? StateOutcome(JsonElement record, string? logDir = null, int? wrapperExit = null)
        {
            if (Time(Member(record, "completedAt")) == null || Integer(Member(record, "exitCode")) is not int exit)
                return null;
            var reasons = Member(record, "reasons");
            if (Present(reasons) && (reasons!.Value.ValueKind != JsonValueKind.Array || reasons.Value.EnumerateArray().Any(item => !IsString(item))))
                return null;
            var abort = Present(reasons) ? reasons!.Value.EnumerateArray().Select(item => item.GetString()!)
                .FirstOrDefault(reason => reason.StartsWith("repository-invariant-", StringComparison.Ordinal)) : null;
            if (abort != null)
                return new(WatchQualDisposition.Aborted, BoundedReason(abort, "repository-invariant-failed"), exit, LogDir: logDir, WrapperExit: wrapperExit);
            var tests = Boolean(Member(record, "testsPassed"));
            var coverage = Boolean(Member(record, "coverageComplete"));
            return tests == null || coverage == null ? null
                : new(WatchQualDisposition.Completed, "completed", exit, LogDir: logDir, WrapperExit: wrapperExit, TestsPassed: tests, CoverageComplete: coverage);
        }

        internal static bool StorageError(Exception error) => OperatorRcStatus.ReadError(error) || error is InvalidDataException;
    }

    internal sealed class WatchQualPublisher
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };

        private readonly IFileSystem _files;
        private readonly WatchQualKey _key;
        private readonly string _stem;
        private bool _published;

        private WatchQualPublisher(IFileSystem files, WatchQualKey key, string stem)
        {
            _files = files;
            _key = key;
            _stem = stem;
        }

        internal string Nonce { get; } = Guid.NewGuid().ToString("N");

        internal static WatchQualPublisher? Claim(IFileSystem files, string root, WatchQualKey key, NightlyHost host,
            out bool alreadyClaimed, DateTime? supervisorStart = null)
        {
            alreadyClaimed = false;
            string? claimPath = null;
            var created = false;
            try
            {
                if (!key.Valid || !files.Directory.Exists(root))
                    throw new InvalidDataException("invalid-claim-key-or-root");
                var stem = key.PathStem(files, root);
                var directory = files.Path.GetDirectoryName(stem)!;
                RequireOwnedDirectory(files, files.Path.GetFullPath(root));
                files.Directory.CreateDirectory(directory);
                RequireOwnedDirectory(files, files.Path.GetFullPath(directory));

                var publisher = new WatchQualPublisher(files, key, stem);
                claimPath = stem + ".claim";
                using var claim = files.FileStream.New(claimPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                created = true;
                var pid = key.Scope == "run" ? host.Processes.CurrentPid : (int?)null;
                JsonSerializer.Serialize(claim, new
                {
                    key.RunId, key.Attempt, key.Scope, key.Suite, key.Chunk, publisher.Nonce, pid,
                    processStartedAt = supervisorStart,
                }, Json);
                claim.Flush();
                return publisher;
            }
            catch (Exception error) when (WatchQualVerdict.StorageError(error) || error is InvalidOperationException)
            {
                alreadyClaimed = !created && claimPath != null && files.File.Exists(claimPath);
                Diagnose(host, "claim-withheld");
                return null;
            }
        }

        internal void PublishRun(string statePath, int wrapperExit, NightlyHost host)
        {
            var unverified = new WatchQualVerdict(WatchQualDisposition.Unverified, "unbound-wrapper-state", WrapperExit: wrapperExit);
            WatchQualVerdict verdict = unverified;
            var state = Read(_files, statePath);
            if (state.Ok && state.Record is { } record && _key.Matches(record)
                && Str(Member(record, "watchQualLaunchNonce")) == Nonce)
            {
                try
                {
                    var logDir = WatchQualVerdict.CanonicalDirectory(_files, Str(Member(record, "logDir")));
                    if (logDir != null)
                    {
                        var outcome = WatchQualVerdict.StateOutcome(record, logDir, wrapperExit);
                        var schedule = WatchQualRunFiles.ReadSchedule(_files, logDir);
                        if (outcome != null && schedule.RunId == _key.RunId && schedule.Attempt == _key.Attempt
                            && schedule.LaunchGeneration == Nonce)
                        {
                            var slots = WatchQualRunFiles.ReadChunkSlots(_files, logDir, schedule);
                            verdict = unverified with { LogDir = logDir, Reason = "unverified-chunk-artifact" };
                            var artifacts = WatchQualRunFiles.ChunkArtifactsDigest(_files, logDir, schedule, slots);
                            if (artifacts != null) verdict = outcome with
                            {
                                ScheduleSha256 = schedule.Digest,
                                ChunkReceiptsSha256 = WatchQualRunFiles.ChunkReceiptsDigest(schedule, slots),
                                ChunkArtifactsSha256 = artifacts,
                            };
                        }
                        else verdict = unverified with { LogDir = logDir, Reason = "unbound-wrapper-schedule" };
                    }
                }
                catch (Exception error) when (WatchQualVerdict.StorageError(error))
                {
                    // The unverified receipt still describes the owned wrapper exit.
                }
            }
            Publish(verdict, host);
        }

        internal void Publish(WatchQualVerdict verdict, NightlyHost host)
        {
            if (_published) return;
            _published = true;
            var temp = _stem + "." + Nonce + ".tmp";
            var created = false;
            try
            {
                RequireOwnedDirectory(_files, _files.Path.GetFullPath(_files.Path.GetDirectoryName(_stem)!));
                using (var stream = _files.FileStream.New(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    JsonSerializer.Serialize(stream, new
                    {
                        format = WatchQualVerdict.Format, _key.RunId, _key.Attempt, _key.Scope, _key.Suite, _key.Chunk,
                        Nonce, terminalAtUtc = host.UtcNow.ToUniversalTime(),
                        disposition = verdict.Disposition switch
                        {
                            WatchQualDisposition.ApprovedSkip => "approved-skip",
                            WatchQualDisposition.CompletedCommand => "completed-command",
                            _ => verdict.Disposition.ToString().ToLowerInvariant(),
                        },
                        verdict.Reason, verdict.ExitCode, verdict.TrxSha256, verdict.LogDir, verdict.WrapperExit,
                        verdict.TestsPassed, verdict.CoverageComplete, verdict.ClientSha256,
                        verdict.ScheduleSha256, verdict.ChunkReceiptsSha256, verdict.ChunkArtifactsSha256,
                        LaunchGeneration = _key.Scope == "chunk" ? WatchQualVerdict.LaunchNonce(host) : null,
                    }, Json);
                    stream.Flush();
                }
                _files.File.Move(temp, _stem + ".json", overwrite: false);
                created = false;
            }
            catch (Exception error) when (WatchQualVerdict.StorageError(error))
            {
                Diagnose(host, "publication-withheld");
            }
            finally
            {
                if (created)
                {
                    try
                    {
                        RequireOwnedDirectory(_files, _files.Path.GetFullPath(_files.Path.GetDirectoryName(_stem)!));
                        _files.File.Delete(temp);
                    }
                    catch (Exception error) when (WatchQualVerdict.StorageError(error)) { Diagnose(host, "temp-cleanup-withheld"); }
                }
            }
        }

        private static void RequireOwnedDirectory(IFileSystem files, string directory)
        {
            for (var path = directory; !string.IsNullOrEmpty(path); path = files.Path.GetDirectoryName(path))
            {
                var attributes = files.File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    throw new InvalidDataException("unsupported-verdict-directory");
            }
        }

        internal static void Diagnose(NightlyHost host, string reason)
        {
            try { host.Error.WriteLine("watch-qual evidence: " + reason); }
            catch (Exception error) when (WatchQualVerdict.StorageError(error) || error is ObjectDisposedException) { }
        }
    }

    internal sealed record WatchQualTrxSnapshot(WatchQualArtifactStamp Stamp, string Digest);

    internal readonly record struct WatchQualArtifactStamp(bool Known, string? Value)
    {
        internal static WatchQualArtifactStamp Read(IFileSystem files, string path)
        {
            try { return new(true, WatchQualRunFiles.StampIfPresent(files, path)); }
            catch (Exception error) when (WatchQualVerdict.StorageError(error)) { return default; }
        }

        internal bool IsNewSince(WatchQualArtifactStamp before) =>
            Known && Value != null && before.Known && Value != before.Value;
    }
}
