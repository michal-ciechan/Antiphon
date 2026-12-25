// GitHub #188: recover AlwaysOn Herdr seats after a server outage, and the stale restart lock check it starts with. The
// CLI runs them as
//
//   antiphon-scripts apphost-restart-lock [--clear]
//   antiphon-scripts recover-always-on [--clear-stale-restart-lock] [--dry-run] [--keep-herdr-holds]
//
// apphost-restart-lock reads logs/apphost.restart.lock of the checkout and says what it is, with the evidence: absent;
// expired (older than LockMaxAgeMinutes, restart-apphost already ignores it); held (the holder may be alive, a launch lock
// is held, the server answers on 17202, or a launch is present); or stale: a readable lock whose holder process no longer
// exists (Dead, never Unknown), with no launch lock, the server port refusing connections and no launch present. Only
// --clear deletes it, and only a stale or expired lock: the lock is inspected again, opened exclusively (a live holder's
// stream refuses the open) and deleted when it still holds the same line. It never kills anything.
//
// recover-always-on runs the same lock check first (a held lock refuses, exit 3; a stale one is cleared only with
// --clear-stale-restart-lock), then GET /health, then POST /api/operator/always-on/recover with the operator token, and
// prints one line per AlwaysOn Herdr seat: what the server did (resumed with its prior session, held as
// NativeSessionMissing, left alone, refused). It never restarts the AppHost, never kills a session, never fresh-starts a
// seat and never retries a refused one. --dry-run asks the server what it would do; --keep-herdr-holds does not
// acknowledge a Herdr failure hold (such a seat then reports refused).
//
// Exit codes. apphost-restart-lock: 0 reported (or cleared), 3 --clear refused (the lock is not stale; nothing deleted).
// recover-always-on: 0 the server answered (each seat's outcome printed), 1 the server is not healthy or the request
// failed, 3 a restart or launch is in flight (nothing done). Usage is 2 for both. Plain C#: no PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>What the restart lock is (GitHub #188).</summary>
    public sealed class AppHostRestartLockReport
    {
        /// <summary>absent, expired, held or stale.</summary>
        public string State { get; init; } = "absent";

        /// <summary>The lock as read.</summary>
        public AppHostLockInfo Lock { get; init; }

        /// <summary>The trimmed line the lock held when it was read (null when it could not be read).</summary>
        public string Line { get; init; }

        /// <summary>The evidence, one operator line each.</summary>
        public IReadOnlyList<string> Evidence { get; init; } = Array.Empty<string>();

        /// <summary>The lock may be deleted (stale or expired).</summary>
        public bool Clearable => State == "stale" || State == "expired";
    }

    /// <summary>The stale restart lock check and its safe clear (GitHub #188).</summary>
    public static class AppHostRestartLockCheck
    {
        /// <summary>The lock's path in the checkout.</summary>
        public static string PathOf(IAppHostPlatform platform, string root) => AppHost.LogFile(platform.Files, root, "apphost.restart.lock");

        /// <summary>Reads the restart lock and judges it; never changes anything.</summary>
        public static AppHostRestartLockReport Inspect(IAppHostPlatform platform, string root, DateTime nowUtc, int maxAgeMinutes = AppHost.LockMaxAgeMinutes)
        {
            if (platform == null) throw new ArgumentNullException(nameof(platform));
            var path = PathOf(platform, root);
            var info = AppHostLocks.Read(platform, path, nowUtc);
            if (!info.Exists) return new AppHostRestartLockReport { State = "absent", Lock = info, Evidence = new[] { "restart lock: none (" + path + ")" } };
            string line = null;
            try { line = AppHostLaunchLog.ReadShared(platform.Files, path)?.Trim(); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            var evidence = new List<string>
            {
                "restart lock: " + path,
                "  holder PID " + (info.ProcessId.HasValue ? info.ProcessId.Value.ToString(CultureInfo.InvariantCulture) : "unreadable") + ": " + info.HolderState,
                "  stamp " + info.StampText + " (" + info.AgeText + ")",
            };
            if (info.AgeMinutes.HasValue && info.AgeMinutes.Value >= maxAgeMinutes)
            {
                evidence.Add("  older than " + maxAgeMinutes.ToString(CultureInfo.InvariantCulture) + " min: restart-apphost already ignores it");
                return new AppHostRestartLockReport { State = "expired", Lock = info, Line = line, Evidence = evidence };
            }
            var launch = AppHostLocks.Active(platform, AppHost.LogFile(platform.Files, root, "apphost.launch.lock"), maxAgeMinutes, "launch lock", nowUtc);
            evidence.Add("  launch lock: " + (launch ?? "none"));
            var health = platform.Get("http://localhost:" + AppHost.ServerPort.ToString(CultureInfo.InvariantCulture) + "/health", 5);
            var refused = health.StatusCode != 200 && AppHostProbes.IsConnectionRefused(health.Error);
            evidence.Add("  server port " + AppHost.ServerPort.ToString(CultureInfo.InvariantCulture) + ": "
                + (refused ? "connection refused" : health.StatusCode.HasValue ? "answered " + health.StatusCode.Value.ToString(CultureInfo.InvariantCulture) : "no answer (" + (health.Error ?? "unknown") + ")"));
            var activity = AppHostDeadLaunch.Activity(platform, root, info);
            evidence.Add("  launcher activity: " + activity);
            var stale = info.Readable && info.ProcessId.GetValueOrDefault() > 0 && info.HolderState == "Dead" && launch == null && refused && activity != "Present";
            evidence.Add(stale
                ? "  stale: the holder is gone, no launch lock, the server port refuses connections and no launch is present"
                : "  held: " + HeldReason(info, launch, refused, activity));
            return new AppHostRestartLockReport { State = stale ? "stale" : "held", Lock = info, Line = line, Evidence = evidence };
        }

        private static string HeldReason(AppHostLockInfo info, string launch, bool refused, string activity)
        {
            var reasons = new List<string>();
            if (!info.Readable || info.ProcessId.GetValueOrDefault() <= 0) reasons.Add("the lock does not name a holder");
            else if (info.HolderState != "Dead") reasons.Add("the holder may be alive (" + info.HolderState + ")");
            if (launch != null) reasons.Add("a launch lock is held");
            if (!refused) reasons.Add("the server port does not refuse connections");
            if (activity == "Present") reasons.Add("a launch is present");
            return reasons.Count == 0 ? "not proven stale" : string.Join("; ", reasons);
        }

        /// <summary>
        /// Deletes a stale or expired lock: inspects it again, requires the same line as <paramref name="report"/>, opens it
        /// exclusively (a live holder's stream refuses) and deletes it when it still holds that line. Null when it was
        /// cleared, else why not (nothing deleted).
        /// </summary>
        public static string Clear(IAppHostPlatform platform, string root, DateTime nowUtc, AppHostRestartLockReport report, int maxAgeMinutes = AppHost.LockMaxAgeMinutes)
        {
            if (report == null || !report.Clearable) return "the restart lock is not stale" + (report == null ? "" : " (" + report.State + ")");
            var again = Inspect(platform, root, nowUtc, maxAgeMinutes);
            if (!again.Clearable) return "the restart lock is no longer stale (" + again.State + ")";
            if (string.IsNullOrEmpty(report.Line) || !string.Equals(again.Line, report.Line, StringComparison.Ordinal)) return "the restart lock changed since it was inspected";
            var files = platform.Files;
            var path = PathOf(platform, root);
            try
            {
                string held;
                using (var stream = files.FileStream.New(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                using (var reader = new StreamReader(stream))
                    held = reader.ReadToEnd().Trim();
                if (!string.Equals(held, report.Line, StringComparison.Ordinal)) return "the restart lock changed since it was inspected";
                files.File.Delete(path);
                return null;
            }
            catch (FileNotFoundException) { return null; }
            catch (IOException e) { return "the restart lock is open by another process (" + e.Message + ")"; }
            catch (UnauthorizedAccessException e) { return "the restart lock could not be deleted (" + e.Message + ")"; }
        }
    }

    /// <summary>The apphost-restart-lock command's options.</summary>
    public sealed class AppHostRestartLockOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "apphost-restart-lock [--clear]";

        /// <summary>Delete the lock when it is stale.</summary>
        public bool Clear { get; init; }

        /// <summary>The checkout whose lock is read.</summary>
        public string RepoRoot { get; init; } = "";

        /// <summary>The flags after the command name; the checkout comes from the CLI.</summary>
        public static AppHostRestartLockOptions Parse(IReadOnlyList<string> arguments, string repoRoot)
        {
            var flags = NightlyArgs.Parse(arguments, Array.Empty<string>(), new[] { "--clear" });
            return new AppHostRestartLockOptions { Clear = flags.Switch("--clear"), RepoRoot = repoRoot ?? "" };
        }
    }

    /// <summary>The apphost-restart-lock command.</summary>
    public static class AppHostRestartLock
    {
        /// <summary>Reports the lock; with --clear deletes a stale or expired one. Exit 0, or 3 when --clear refused.</summary>
        public static int Run(AppHostRestartLockOptions options, NightlyHost host, IAppHostPlatform platform)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            var report = AppHostRestartLockCheck.Inspect(platform, options.RepoRoot, host.UtcNow);
            foreach (var line in report.Evidence) host.Out.WriteLine(line);
            if (!options.Clear)
            {
                if (report.State == "stale") host.Out.WriteLine("Clear it with: scripts/antiphon apphost-restart-lock --clear");
                return 0;
            }
            if (report.State == "absent") return 0;
            var refusal = AppHostRestartLockCheck.Clear(platform, options.RepoRoot, host.UtcNow, report);
            if (refusal != null)
            {
                host.Out.WriteLine("REFUSED: " + refusal + ". Nothing was deleted.");
                return 3;
            }
            host.Out.WriteLine("Cleared " + AppHostRestartLockCheck.PathOf(platform, options.RepoRoot) + ". Nothing was killed.");
            return 0;
        }
    }

    /// <summary>The recover-always-on command's options.</summary>
    public sealed class AlwaysOnRecoveryOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "recover-always-on [--clear-stale-restart-lock] [--dry-run] [--keep-herdr-holds]";

        /// <summary>Delete a stale restart lock first.</summary>
        public bool ClearStaleRestartLock { get; init; }

        /// <summary>Ask the server what it would do; change nothing.</summary>
        public bool DryRun { get; init; }

        /// <summary>Do not acknowledge Herdr failure holds.</summary>
        public bool KeepHerdrHolds { get; init; }

        /// <summary>The checkout whose restart lock is read.</summary>
        public string RepoRoot { get; init; } = "";

        /// <summary>The API base (ANTIPHON_API), without a trailing slash.</summary>
        public string Api { get; init; } = OperatorApi.DefaultApi;

        /// <summary>The operator token file.</summary>
        public string OperatorTokenFile { get; init; } = "";

        /// <summary>The flags after the command name; the checkout, the API and the token file come from the CLI.</summary>
        public static AlwaysOnRecoveryOptions Parse(IReadOnlyList<string> arguments, string repoRoot, string api, string operatorTokenFile)
        {
            var flags = NightlyArgs.Parse(arguments, Array.Empty<string>(), new[] { "--clear-stale-restart-lock", "--dry-run", "--keep-herdr-holds" });
            return new AlwaysOnRecoveryOptions
            {
                ClearStaleRestartLock = flags.Switch("--clear-stale-restart-lock"),
                DryRun = flags.Switch("--dry-run"),
                KeepHerdrHolds = flags.Switch("--keep-herdr-holds"),
                RepoRoot = repoRoot ?? "",
                Api = OperatorApi.Base(api),
                OperatorTokenFile = operatorTokenFile ?? "",
            };
        }
    }

    /// <summary>The recover-always-on command.</summary>
    public static class AlwaysOnRecovery
    {
        /// <summary>The server route.</summary>
        public const string Path = "/api/operator/always-on/recover";

        /// <summary>Each request's deadline.</summary>
        public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);

        /// <summary>Runs the recovery (see the file comment for the exit codes).</summary>
        public static int Run(AlwaysOnRecoveryOptions options, NightlyHost host, IAppHostPlatform platform, IFileSystem files, NightlyReportHttp http)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (http == null) throw new ArgumentNullException(nameof(http));

            // 1) The restart lock: a held one means a restart or launch is in flight; leave everything as it is.
            var report = AppHostRestartLockCheck.Inspect(platform, options.RepoRoot, host.UtcNow);
            foreach (var line in report.Evidence) host.Out.WriteLine(line);
            if (report.State == "held")
            {
                host.Out.WriteLine("REFUSED: a restart or launch may be in flight. No seat was touched; nothing was deleted or killed.");
                return 3;
            }
            if (report.State == "stale")
            {
                if (!options.ClearStaleRestartLock)
                    host.Out.WriteLine("The restart lock is stale; re-run with --clear-stale-restart-lock (or apphost-restart-lock --clear) before restart-apphost.");
                else
                {
                    var refusal = AppHostRestartLockCheck.Clear(platform, options.RepoRoot, host.UtcNow, report);
                    if (refusal != null)
                    {
                        host.Out.WriteLine("REFUSED: " + refusal + ". Nothing was deleted; no seat was touched.");
                        return 3;
                    }
                    host.Out.WriteLine("Cleared the stale restart lock.");
                }
            }

            // 2) The server must be up: this command never starts it.
            NightlyReportHttpResponse health;
            try { health = http("GET", options.Api + "/health", new Dictionary<string, string>(StringComparer.Ordinal), null); }
            catch (Exception e)
            {
                host.Out.WriteLine("Server not reachable at " + options.Api + " (" + e.Message + "). Start it with restart-apphost, then re-run. No seat was touched.");
                return 1;
            }
            if (health.Status != 200)
            {
                host.Out.WriteLine("Server not healthy at " + options.Api + " (" + OperatorApi.Failure(health) + "). No seat was touched.");
                return 1;
            }

            // 3) The server's recovery action, per seat.
            var token = OperatorApi.ReadToken(files, options.OperatorTokenFile, out var tokenRefusal);
            if (token == null)
            {
                host.Error.WriteLine(tokenRefusal);
                return 1;
            }
            var headers = new Dictionary<string, string>(StringComparer.Ordinal) { [OperatorApi.OperatorTokenHeader] = token };
            var body = new JsonObject { ["dryRun"] = options.DryRun, ["resetHerdrFailureHold"] = !options.KeepHerdrHolds };
            NightlyReportHttpResponse answer;
            try { answer = http("POST", options.Api + Path, headers, OperatorApi.Json(body)); }
            catch (Exception e)
            {
                host.Error.WriteLine("Recover AlwaysOn seats request failed: " + e.Message);
                return 1;
            }
            if (!OperatorApi.Succeeded(answer))
            {
                host.Error.WriteLine("Recover AlwaysOn seats request failed: " + OperatorApi.Failure(answer));
                return 1;
            }
            foreach (var line in Lines(answer.Body)) host.Out.WriteLine(line);
            return 0;
        }

        /// <summary>The report as operator lines: a heading, then "  outcome  name (agent id): detail" per seat.</summary>
        public static IReadOnlyList<string> Lines(string json)
        {
            JsonObject report;
            try { report = JsonNode.Parse(json ?? "") as JsonObject; }
            catch (JsonException) { report = null; }
            if (report == null) return new[] { "Unreadable answer: " + (json ?? "").Trim() };
            var seats = report["seats"] as JsonArray ?? new JsonArray();
            var dry = report["dryRun"] is JsonValue d && d.TryGetValue<bool>(out var flag) && flag;
            var lines = new List<string> { "AlwaysOn Herdr seats: " + seats.Count.ToString(CultureInfo.InvariantCulture) + (dry ? " (dry run: nothing changed)" : "") };
            foreach (var seat in seats.OfType<JsonObject>())
            {
                lines.Add("  " + Text(seat["outcome"]) + "  " + Text(seat["agentName"]) + " (" + Text(seat["agentId"]) + "): " + Text(seat["detail"]));
            }
            return lines;
        }

        private static string Text(JsonNode node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : node?.ToJsonString() ?? "";
    }
}
