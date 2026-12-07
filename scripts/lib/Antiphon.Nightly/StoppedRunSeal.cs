// Qualification restart seal: consult the supervisor's existing terminal-state and process custody records.
#nullable disable
using System;
using System.Globalization;
using System.IO;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    internal static class StoppedRunSeal
    {
        public const string Locator = "restart-supervision.json";
        public static readonly TimeSpan QuietWindow = TimeSpan.FromSeconds(30);
        private static readonly IFileSystem Files = new FileSystem();

        public static bool IsNativeOwner(HistoryWalkFile file) =>
            file.Name.StartsWith("owner-", StringComparison.Ordinal) && file.Extension == ".json";

        // Called by qualification-supervise after it has joined the launch driver. The locator is useful only
        // on the originating host and boot, with both the terminal state and released ownership still verifiable.
        public static void Record(IFileSystem files, QualificationSuperviseOptions options)
        {
            var state = RcQualificationRecords.Read(files, Path.Combine(options.TaskRoot, "own-last-run.json"));
            var root = Text(state.Record, "logDir");
            if (!Terminal(state.Record, options.RunId) || !Path.IsPathFullyQualified(root)
                || !StoppedSeedFiles.UnderRoot(HistoryLinkCache.FullPath(root), HistoryLinkCache.FullPath(options.LogRoot))) return;
            var processes = new NightlyProcessTable();
            var scope = processes.RestartProcessScope();
            var bootId = processes.BootId();
            if (string.IsNullOrEmpty(scope) || string.IsNullOrEmpty(bootId)) return;
            var record = new JsonObject
            {
                ["runId"] = options.RunId, ["taskRoot"] = Path.GetFullPath(options.TaskRoot),
                ["stateRoot"] = Path.GetFullPath(options.StateRoot), ["processScope"] = scope, ["bootId"] = bootId,
            };
            var path = Path.Combine(root, Locator);
            HistoryLinkCache.AssertNoLink(path);
            EvidenceFiles.WriteAtomic(path, RcQualificationRecords.Compact(record), false);
        }

        public static string Probe(string root, string runId, string sourceSha, RestartEvidenceInventory inventory)
        {
            var context = Read(root, Locator);
            if (!context.Ok || Text(context.Record, "runId") != runId) return "run-supervision-unproven";
            var task = Text(context.Record, "taskRoot");
            var state = Text(context.Record, "stateRoot");
            if (!Path.IsPathFullyQualified(task) || !Path.IsPathFullyQualified(state) || !Directory.Exists(state))
                return "run-supervision-unproven";
            var processes = new NightlyProcessTable();
            var scope = processes.RestartProcessScope();
            var bootId = processes.BootId();
            if (string.IsNullOrEmpty(scope) || string.IsNullOrEmpty(bootId)
                || Text(context.Record, "processScope") != scope || Text(context.Record, "bootId") != bootId)
                return "run-host-unproven";

            var copy = Read(task, "own-last-run.json");
            var current = Read(state, "last-run.json");
            bool MatchesTerminal(JsonElement? record) => Terminal(record, runId) && Text(record, "sha") == sourceSha
                && SamePath(Text(record, "logDir"), root);
            if (!MatchesTerminal(copy.Record)
                || (current.Status != "missing" && (!current.Ok
                    || (Text(current.Record, "runId") == runId && !MatchesTerminal(current.Record)))))
                return "run-state-not-terminal";

            // Even a stale or unreadable lock cannot establish release of ownership.
            if (Read(state, "run.lock").Status != "missing") return "run-lock-held";
            var tolerance = RcQualificationOwner.ToleranceMilliseconds(RcReceiptScope.CurrentPlatform());
            foreach (var name in new[] { "supervisor-identity.json", "launch-child.json" })
            {
                var identity = Read(task, name);
                if (!identity.Ok || Text(identity.Record, "runId") != runId) return "run-process-unproven";
                var observation = RcQualificationOwner.Observe(identity.Record, processes, tolerance);
                if (observation.Status == "alive") return "run-process-live";
                if (observation.Status is not ("absent" or "reused")) return "run-process-unproven";
            }
            var exitPath = Path.Combine(task, "commission-exit.txt");
            try
            {
                HistoryLinkCache.AssertNoLink(exitPath);
                if (new FileInfo(exitPath).Length > 32 || !int.TryParse(File.ReadAllText(exitPath), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out _)) return "run-process-unproven";
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is NightlyRefusal)
            {
                return "run-process-unproven";
            }

            if (inventory.Files.Any(file => file.Name == NightlyChunkIdleMonitor.HeartbeatFile))
                return "run-process-unproven";
            foreach (var file in inventory.Files.Where(file => file.Name == "active-chunk.json"))
            {
                var active = RcQualificationRecords.Read(Files, file.FullName);
                if (!active.Ok || Text(active.Record, "runId") != runId || Text(active.Record, "state") != "Idle")
                    return "run-process-unproven";
            }
            foreach (var file in inventory.Files.Where(IsNativeOwner))
            {
                var owner = RcQualificationRecords.Read(Files, file.FullName);
                if (!owner.Ok || Text(owner.Record, "runId") != TestPhaseRecords.OwnerRunKey(runId)
                    || !True(owner.Record, "jobEmpty") || !True(owner.Record, "childrenExited")
                    || !True(owner.Record, "outputDrained")
                    || RcQualificationRecords.Time(RcQualificationRecords.Member(owner.Record, "rootExitedAtUtc")) == null
                    || RcQualificationRecords.Member(owner.Record, "remainingProcessCount")?.GetRawText() != "0")
                    return "run-process-unproven";
                var descendants = RcQualificationRecords.Member(owner.Record, "descendants");
                if (descendants?.ValueKind != JsonValueKind.Array) return "run-process-unproven";
                foreach (var child in descendants.Value.EnumerateArray())
                {
                    var id = RcQualificationRecords.Member(child, "pid");
                    if (id?.ValueKind != JsonValueKind.Number || !id.Value.TryGetInt32(out var pid) || pid <= 0)
                        return "run-process-unproven";
                    try { if (processes.IsAlive(pid)) return "run-process-live"; }
                    catch (System.ComponentModel.Win32Exception) { return "run-process-unproven"; }
                }
            }
            return null;
        }

        private static bool Terminal(JsonElement? record, string runId) =>
            Text(record, "runId") == runId && Text(record, "phase") is "final" or "stopped" or "completed"
            && RcQualificationRecords.Time(RcQualificationRecords.Member(record, "completedAt")) != null;

        private static bool SamePath(string left, string right) =>
            Path.IsPathFullyQualified(left) && StoppedSeedFiles.UnderRoot(HistoryLinkCache.FullPath(left), right)
            && StoppedSeedFiles.UnderRoot(right, HistoryLinkCache.FullPath(left));

        private static RcQualificationRead Read(string root, string leaf) => RcQualificationRecords.Read(Files, Path.Combine(root, leaf));
        private static string Text(JsonElement? record, string name) => RcQualificationRecords.Text(RcQualificationRecords.Member(record, name));
        private static bool True(JsonElement? record, string name) => RcQualificationRecords.Member(record, name)?.ValueKind == JsonValueKind.True;
    }
}
