// CARD-0824 S1, CARD-1960: runner workspace slots. It replaced scripts/workspace-slots.ps1 (deleted 2026-11-23, unit 21 of
// docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md); the CLI runs it as `antiphon-scripts workspace-slots <verb>`.
//
//   workspace-slots cold-reset --runner server2 [--slot ws-03,ws-01] --reason "why"
//   workspace-slots cold-reset --all-runners --reason "rc qualification rc/<date> <sha12>"
//   workspace-slots release --runner server2 --dir-id <12hex> --disposition Pushed --reason "why"
//
// cold-reset calls POST /api/session-runners/{runnerId}/workspace-slots/cold-reset with the operator token from the owner-only
// file the server creates at startup (the CLI passes ANTIPHON_OPERATOR_TOKEN_FILE, else the server's default path); the token
// is never printed. Without --slot every slot of the runner is targeted. A Free slot is cold-reset at once; a leased slot only
// records the request as pending and runs it inside its release, so the call never waits for leased slots. --all-runners
// targets every non-retired runner advertising workspaceSlotV1. The request id and each slot's outcome are printed. After the
// resets (CARD-2503) one GET /api/session-runners reads each answering runner's heartbeat workspaceSlotPool and prints
// runner=<id> quarantined=<n> open=<open>/<limit>[ degraded]; open=unknown when the row, its pool or the GET is unavailable (a
// failed GET is also reported on stderr) and never changes the exit. Exit 0 when every runner answered with no quarantined slot
// and no degraded pool; 1 when any call failed, any slot outcome is quarantined or any observed pool is degraded. The gate only
// reports: it never releases, disposes of or deletes a quarantine.
//
// release (CARD-1960) calls POST /api/session-runners/{runnerId}/workspace-slots/quarantine/{dirId}/release with the same
// token. It releases one open quarantined directory: --dir-id is the dirId of the runner ledger's quarantinedDirectories entry.
// --disposition Pushed rechecks that the work is published and clean first (CARD-2744: a directory already gone closes when
// its recorded head, task branch and registration history are on origin); AcceptLoss retains the diff and untracked files
// under /work/retained/quarantine/<dirId>/; Removed deletes with no check, so use Pushed for published residue and keep
// Removed for a fixed blocker. It prints runner=<id> dir=<dirId> outcome=<outcome> [detail]. Exit 0 only when the runner
// removed the directory, 1 when it refused, failed the removal or the call failed, 2 on a usage error (NightlyUsageException)
// or an unreadable token file. The requester defaults to "workspace-slots.ps1" (the label the script sent, kept) or
// "task <ANTIPHON_TASK_ID>". Plain C#: no PowerShell types. ASCII only.
//
// CARD-2140 S3b-2, runner desktop (the direct runner): list and inspect read the slot ledger once with
// GET /api/session-runners/desktop/workspace-slots; cold-reset and release go to the same routes as on server2, and the server
// forwards them to the direct runner. record calls POST /api/session-runners/{runnerId}/workspace-slots/{slotId}/record-release
// for a workspace_slot_release_stuck slot; on runner desktop the server then asks the runner to free the lease and the answer is
// printed as runnerRelease=<outcome> (already_free: freed before; not_held: the slot moved on; unknown (...): run it again).
//   workspace-slots list --runner desktop
//   workspace-slots inspect --runner desktop --slot ws-01
//   workspace-slots record --runner desktop --slot ws-01 --task-id <guid> --generation <n> --reason "why"
// list and inspect exit 0 when the read answered (inspect: and named a slot of the ledger), 1 otherwise; record exits 0 when the
// release is recorded and the runner freed the lease or no longer holds it (named runner: when recorded), 1 otherwise.
#nullable disable
using System;
using Antiphon.SessionRunner.Contracts;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>The workspace-slots command's options (workspace-slots.ps1 &lt;verb&gt; -Runner -AllRunners -Slot -DirId -Disposition -Reason -Requester).</summary>
    public sealed class WorkspaceSlotsOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "workspace-slots <list|inspect|cold-reset|release|release-terminal|record> (--runner <id> | --all-runners) [--slot <ws-01,ws-02>] [--dir-id <12hex>]"
            + " [--disposition Pushed|AcceptLoss|Removed] [--task-id <guid> --generation <n> --revision <guid>] --reason <why> [--requester <who>]";

        /// <summary>The requester when none is given and no task id is set: the label the deleted script sent.</summary>
        public const string DefaultRequester = "workspace-slots.ps1";

        private static readonly string[] Dispositions = { "Pushed", "AcceptLoss", "Removed" };

        private static readonly Regex DirIdPattern = new Regex("^[0-9a-f]{12}$", RegexOptions.CultureInvariant);

        public Guid TargetTaskId { get; init; }
        public Guid Revision { get; init; }
        public int Generation { get; init; }

        /// <summary>cold-reset, release or release-terminal.</summary>
        public string Verb { get; init; } = "cold-reset";

        /// <summary>The runner; empty with --all-runners.</summary>
        public string Runner { get; init; } = "";

        /// <summary>cold-reset: every non-retired runner that advertises workspaceSlotV1.</summary>
        public bool AllRunners { get; init; }

        /// <summary>cold-reset: the slots; empty: all of them.</summary>
        public IReadOnlyList<string> Slots { get; init; } = Array.Empty<string>();

        /// <summary>release: the quarantined directory's dirId.</summary>
        public string DirId { get; init; } = "";

        /// <summary>release: Pushed, AcceptLoss or Removed, in its canonical spelling.</summary>
        public string Disposition { get; init; } = "";

        /// <summary>Why.</summary>
        public string Reason { get; init; } = "";

        /// <summary>Who asked.</summary>
        public string Requester { get; init; } = DefaultRequester;

        /// <summary>The API base (ANTIPHON_API), without a trailing slash.</summary>
        public string Api { get; init; } = OperatorApi.DefaultApi;

        /// <summary>The task token (ANTIPHON_TASK_TOKEN); empty: no task token header.</summary>
        public string TaskToken { get; init; } = "";

        /// <summary>The operator token file.</summary>
        public string OperatorTokenFile { get; init; } = "";

        /// <summary>
        /// The verb and the flags after the command name; the API, the task token, the token file and the task id (the default
        /// requester) come from the CLI. Every target and usage error is a NightlyUsageException naming workspace_slots_target.
        /// </summary>
        public static WorkspaceSlotsOptions Parse(IReadOnlyList<string> arguments, string api, string taskToken, string operatorTokenFile, string taskId)
        {
            var verb = arguments != null && arguments.Count > 0 ? arguments[0] ?? "" : "";
            if (verb is "list" or "inspect" or "record")
                return ParseLedgerVerb(verb, arguments, api, taskToken, operatorTokenFile, taskId);
            var terminal = verb == "release-terminal";
            if (!terminal && verb != "cold-reset" && verb != "release")
                throw new NightlyUsageException("the first argument must be list, inspect, cold-reset, release, release-terminal or record");
            var flags = terminal
                ? NightlyArgs.Parse(arguments.Skip(1).ToArray(), new[] { "--runner", "--slot", "--task-id", "--generation", "--revision", "--reason", "--requester" }, Array.Empty<string>())
                : NightlyArgs.Parse(arguments.Skip(1).ToArray(), new[] { "--runner", "--slot", "--dir-id", "--disposition", "--reason", "--requester" }, new[] { "--all-runners" });
            var runner = flags.Value("--runner", "");
            var all = !terminal && flags.Switch("--all-runners");
            var slots = flags.List("--slot");
            var dirId = terminal ? "" : flags.Value("--dir-id", "");
            var disposition = terminal ? "" : flags.Value("--disposition", "");
            var reason = flags.Value("--reason", "");
            if (string.IsNullOrEmpty(reason)) throw new NightlyUsageException("missing --reason");
            Guid targetId = default, revision = default;
            var generation = 0;
            if (terminal && (runner.IndexOfAny(new[] { '*', '?', ',', '/', '\\' }) >= 0
                || !TerminalSlotRelease.IsSlotId(flags.Value("--slot")) || string.IsNullOrWhiteSpace(reason)
                || !Guid.TryParse(flags.Value("--task-id"), out targetId) || targetId == Guid.Empty
                || !Guid.TryParse(flags.Value("--revision"), out revision) || revision == Guid.Empty
                || !int.TryParse(flags.Value("--generation"), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out generation) || generation <= 0))
                throw new NightlyUsageException("workspace_slots_target: release-terminal requires one runner, slot, task GUID, positive generation, revision GUID and reason.");
            if (disposition.Length > 0)
            {
                // The script's ValidateSet ignored case; the route compares ordinally, so the canonical spelling is sent.
                var canonical = Dispositions.FirstOrDefault(name => string.Equals(name, disposition, StringComparison.OrdinalIgnoreCase));
                if (canonical == null) throw new NightlyUsageException("--disposition must be Pushed, AcceptLoss or Removed, not '" + disposition + "'");
                disposition = canonical;
            }
            if (verb == "release")
            {
                if (all || slots.Count > 0 || string.IsNullOrWhiteSpace(runner))
                    throw new NightlyUsageException("workspace_slots_target: release names one runner's quarantined directory; use --runner and --dir-id, not --all-runners or --slot.");
                if (string.IsNullOrWhiteSpace(dirId) || !DirIdPattern.IsMatch(dirId))
                    throw new NightlyUsageException("workspace_slots_target: release needs --dir-id, the 12 lower-case hex digits of the ledger entry.");
                if (string.IsNullOrWhiteSpace(disposition))
                    throw new NightlyUsageException("workspace_slots_target: release needs --disposition Pushed, AcceptLoss or Removed.");
            }
            else if (!string.IsNullOrWhiteSpace(dirId) || !string.IsNullOrWhiteSpace(disposition))
                throw new NightlyUsageException("workspace_slots_target: --dir-id and --disposition belong to release.");
            if (all && !string.IsNullOrWhiteSpace(runner)) throw new NightlyUsageException("workspace_slots_target: give --runner or --all-runners, not both.");
            if (!all && string.IsNullOrWhiteSpace(runner)) throw new NightlyUsageException("workspace_slots_target: give --runner <name> or --all-runners.");
            if (all && slots.Count > 0) throw new NightlyUsageException("workspace_slots_target: --slot names one runner's slots; use it with --runner.");
            var requester = flags.Value("--requester", "");
            if (string.IsNullOrWhiteSpace(requester)) requester = string.IsNullOrWhiteSpace(taskId) ? DefaultRequester : "task " + taskId;
            return new WorkspaceSlotsOptions
            {
                Verb = verb,
                TargetTaskId = targetId,
                Revision = revision,
                Generation = generation,
                Runner = runner,
                AllRunners = all,
                Slots = slots,
                DirId = dirId,
                Disposition = disposition,
                Reason = reason,
                Requester = requester,
                Api = OperatorApi.Base(api),
                TaskToken = taskToken ?? "",
                OperatorTokenFile = operatorTokenFile ?? "",
            };
        }

        // list, inspect and record name one runner; list and inspect send no reason, so none is asked for.
        private static WorkspaceSlotsOptions ParseLedgerVerb(string verb, IReadOnlyList<string> arguments, string api, string taskToken,
            string operatorTokenFile, string taskId)
        {
            var flags = NightlyArgs.Parse(arguments.Skip(1).ToArray(), new[] { "--runner", "--slot", "--task-id", "--generation", "--reason", "--requester" }, Array.Empty<string>());
            var runner = flags.Value("--runner", "");
            var slot = flags.Value("--slot", "");
            var reason = flags.Value("--reason", "");
            if (string.IsNullOrWhiteSpace(runner) || runner.IndexOfAny(new[] { '*', '?', ',', '/', '\\' }) >= 0)
                throw new NightlyUsageException("workspace_slots_target: " + verb + " names one runner with --runner.");
            Guid targetId = default;
            var generation = 0;
            if (verb == "inspect" && !TerminalSlotRelease.IsSlotId(slot))
                throw new NightlyUsageException("workspace_slots_target: inspect needs --slot <ws-NN>.");
            if (verb == "record" && (!TerminalSlotRelease.IsSlotId(slot) || string.IsNullOrWhiteSpace(reason)
                || !Guid.TryParse(flags.Value("--task-id"), out targetId) || targetId == Guid.Empty
                || !int.TryParse(flags.Value("--generation"), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out generation) || generation <= 0))
                throw new NightlyUsageException("workspace_slots_target: record requires one runner, slot, task GUID, positive generation and reason.");
            if (verb == "list" && slot.Length > 0)
                throw new NightlyUsageException("workspace_slots_target: list reads every slot; use inspect --slot for one.");
            var requester = flags.Value("--requester", "");
            if (string.IsNullOrWhiteSpace(requester)) requester = string.IsNullOrWhiteSpace(taskId) ? DefaultRequester : "task " + taskId;
            return new WorkspaceSlotsOptions
            {
                Verb = verb,
                TargetTaskId = targetId,
                Generation = generation,
                Runner = runner,
                Slots = slot.Length > 0 ? new[] { slot } : Array.Empty<string>(),
                Reason = reason,
                Requester = requester,
                Api = OperatorApi.Base(api),
                TaskToken = taskToken ?? "",
                OperatorTokenFile = operatorTokenFile ?? "",
            };
        }
    }

    /// <summary>The workspace slot cold reset and quarantine release (workspace-slots.ps1).</summary>
    public static class WorkspaceSlots
    {
        /// <summary>Each request's deadline (the runner's quarantine release may take its 5-minute phone-home bound).</summary>
        public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(6);

        /// <summary>Runs the verb: its lines on host.Out; the exit code as the header describes.</summary>
        public static int Run(WorkspaceSlotsOptions options, NightlyHost host, IFileSystem files, NightlyReportHttp http)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (files == null) throw new ArgumentNullException(nameof(files));
            if (http == null) throw new ArgumentNullException(nameof(http));
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(options.TaskToken)) headers[OperatorApi.TaskTokenHeader] = options.TaskToken;
            var token = OperatorApi.ReadToken(files, options.OperatorTokenFile, out var refusal);
            if (token == null)
            {
                host.Error.WriteLine(refusal);
                return 2;
            }
            headers[OperatorApi.OperatorTokenHeader] = token;

            if (options.Verb == "release-terminal")
                return ReleaseTerminal(options, host, http, headers);
            if (options.Verb is "list" or "inspect")
                return ReadLedger(options, host, http, headers);
            if (options.Verb == "record")
                return Record(options, host, http, headers);

            if (options.Verb == "release")
            {
                var body = new JsonObject { ["disposition"] = options.Disposition, ["reason"] = options.Reason, ["requester"] = options.Requester };
                var uri = options.Api + "/api/session-runners/" + Uri.EscapeDataString(options.Runner) + "/workspace-slots/quarantine/" + Uri.EscapeDataString(options.DirId) + "/release";
                JsonNode answer;
                try
                {
                    answer = Post(http, uri, headers, body);
                }
                catch (Exception e)
                {
                    host.Out.WriteLine("runner=" + options.Runner + " dir=" + options.DirId + " failed: " + e.Message);
                    return 1;
                }
                var outcome = Text(Field(answer, "outcome"));
                var line = "runner=" + options.Runner + " dir=" + options.DirId + " outcome=" + outcome;
                var detail = Text(Field(answer, "detail"));
                if (!string.IsNullOrWhiteSpace(detail)) line += " " + detail;
                host.Out.WriteLine(line);
                return string.Equals(outcome, "removed", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
            }

            var runners = new List<string>();
            if (options.AllRunners)
            {
                NightlyReportHttpResponse listed;
                try
                {
                    listed = http("GET", options.Api + "/api/session-runners", headers, null);
                }
                catch (Exception e)
                {
                    host.Error.WriteLine("workspace-slots: GET /api/session-runners failed: " + e.Message);
                    return 1;
                }
                if (!OperatorApi.Succeeded(listed))
                {
                    host.Error.WriteLine("workspace-slots: GET /api/session-runners failed: " + OperatorApi.Failure(listed));
                    return 1;
                }
                var catalogue = string.IsNullOrWhiteSpace(listed.Body) ? null : JsonNode.Parse(listed.Body);
                var rows = catalogue is JsonArray array ? array.ToArray() : catalogue == null ? Array.Empty<JsonNode>() : new[] { catalogue };
                foreach (var row in rows)
                {
                    // Retired runners can still advertise cached features.
                    if (Text(Field(row, "unavailableReason")) == "retired") continue;
                    var features = Field(row, "features");
                    var names = features is JsonArray list ? list.Select(Text) : features == null ? Enumerable.Empty<string>() : new[] { Text(features) };
                    // PowerShell's -contains: case-insensitive.
                    if (names.Any(name => string.Equals(name, "workspaceSlotV1", StringComparison.OrdinalIgnoreCase))) runners.Add(Text(Field(row, "runnerId")));
                }
                if (runners.Count == 0)
                {
                    host.Out.WriteLine("no workspaceSlotV1 targets; nothing to cold-reset");
                    return 0;
                }
            }
            else runners.Add(options.Runner);

            var failed = false;
            var answered = new List<KeyValuePair<string, int>>();
            foreach (var runnerId in runners)
            {
                var body = new JsonObject { ["all"] = options.Slots.Count == 0, ["reason"] = options.Reason, ["requester"] = options.Requester };
                if (options.Slots.Count > 0) body["slots"] = new JsonArray(options.Slots.Select(slot => (JsonNode)JsonValue.Create(slot)).ToArray());
                var uri = options.Api + "/api/session-runners/" + Uri.EscapeDataString(runnerId) + "/workspace-slots/cold-reset";
                try
                {
                    var answer = Post(http, uri, headers, body);
                    host.Out.WriteLine("runner=" + runnerId + " request=" + Text(Field(answer, "requestId")));
                    var slots = Field(answer, "slots");
                    var quarantined = 0;
                    foreach (var outcome in slots is JsonArray items ? items.ToArray() : slots == null ? Array.Empty<JsonNode>() : new[] { slots })
                    {
                        var name = Text(Field(outcome, "outcome"));
                        if (string.Equals(name, "quarantined", StringComparison.Ordinal)) quarantined++;
                        host.Out.WriteLine("  " + Text(Field(outcome, "slotId")) + " " + name);
                    }
                    answered.Add(new KeyValuePair<string, int>(runnerId, quarantined));
                }
                catch (Exception e)
                {
                    failed = true;
                    host.Out.WriteLine("runner=" + runnerId + " failed: " + e.Message);
                }
            }
            if (answered.Count == 0) return failed ? 1 : 0;

            // The post-reset observation: the heartbeat may lag the resets by one interval; the per-slot outcomes above are
            // authoritative for this call's own quarantines.
            var pools = PoolsAfterReset(options, headers, http, host);
            var stop = failed;
            foreach (var runner in answered)
            {
                var line = "runner=" + runner.Key + " quarantined=" + runner.Value;
                if (runner.Value > 0) stop = true;
                if (pools.TryGetValue(runner.Key, out var pool) && pool is JsonObject)
                {
                    line += " open=" + Text(Field(pool, "openQuarantines")) + "/" + Text(Field(pool, "maxQuarantinedDirectories"));
                    if (Field(pool, "degraded") is JsonValue degraded && degraded.GetValueKind() == JsonValueKind.True)
                    {
                        line += " degraded";
                        stop = true;
                    }
                }
                else line += " open=unknown";
                host.Out.WriteLine(line);
            }
            return stop ? 1 : 0;
        }

        // Each catalogue row's workspaceSlotPool by runner id; empty (open=unknown) when the GET fails or answers no array.
        private static Dictionary<string, JsonNode> PoolsAfterReset(WorkspaceSlotsOptions options, IReadOnlyDictionary<string, string> headers, NightlyReportHttp http, NightlyHost host)
        {
            var pools = new Dictionary<string, JsonNode>(StringComparer.Ordinal);
            try
            {
                var listed = http("GET", options.Api + "/api/session-runners", headers, null);
                if (!OperatorApi.Succeeded(listed))
                {
                    host.Error.WriteLine("workspace-slots: GET /api/session-runners failed: " + OperatorApi.Failure(listed));
                    return pools;
                }
                if (!string.IsNullOrWhiteSpace(listed.Body) && JsonNode.Parse(listed.Body) is JsonArray rows)
                {
                    foreach (var row in rows)
                    {
                        var id = Text(Field(row, "runnerId"));
                        if (id.Length > 0 && !pools.ContainsKey(id)) pools[id] = Field(row, "workspaceSlotPool");
                    }
                }
            }
            catch (Exception e)
            {
                host.Error.WriteLine("workspace-slots: GET /api/session-runners failed: " + e.Message);
            }
            return pools;
        }

        // CARD-2140 S3b-2. One GET of the ledger. list: one line per slot and per open quarantine; inspect: the named slot's
        // fields one per line and its open quarantines.
        private static int ReadLedger(WorkspaceSlotsOptions options, NightlyHost host, NightlyReportHttp http, IReadOnlyDictionary<string, string> headers)
        {
            JsonNode ledger;
            try
            {
                var answer = http("GET", options.Api + "/api/session-runners/" + Uri.EscapeDataString(options.Runner) + "/workspace-slots", headers, null);
                if (!OperatorApi.Succeeded(answer)) throw new InvalidOperationException(OperatorApi.Failure(answer));
                ledger = JsonNode.Parse(answer.Body);
            }
            catch (Exception e)
            {
                host.Out.WriteLine("runner=" + options.Runner + " failed: " + e.Message);
                return 1;
            }
            var slots = Items(Field(ledger, "slots"));
            var quarantines = Items(Field(ledger, "quarantines"));
            host.Out.WriteLine("runner=" + options.Runner + " store=" + Text(Field(ledger, "storeId")) + " slots=" + slots.Length + " openQuarantines=" + quarantines.Length);
            if (options.Verb == "inspect")
            {
                var slotId = options.Slots[0];
                var slot = slots.FirstOrDefault(item => Text(Field(item, "slotId")) == slotId);
                if (slot == null)
                {
                    host.Out.WriteLine("  " + slotId + " not in the ledger");
                    return 1;
                }
                foreach (var field in (JsonObject)slot) host.Out.WriteLine("  " + field.Key + "=" + Text(field.Value));
                quarantines = quarantines.Where(item => Text(Field(item, "slotId")) == slotId).ToArray();
            }
            else
            {
                foreach (var slot in slots)
                    host.Out.WriteLine("  " + Text(Field(slot, "slotId")) + " " + Text(Field(slot, "state")) + " generation=" + Text(Field(slot, "generation"))
                        + " task=" + Text(Field(slot, "taskId")) + " branch=" + Text(Field(slot, "branch"))
                        + (Field(slot, "releaseRequested") is JsonValue asked && asked.GetValueKind() == JsonValueKind.True ? " releaseRequested" : ""));
            }
            foreach (var entry in quarantines)
                host.Out.WriteLine("  quarantine dir=" + Text(Field(entry, "dirId")) + " slot=" + Text(Field(entry, "slotId"))
                    + " directoryGeneration=" + Text(Field(entry, "directoryGeneration")) + " task=" + Text(Field(entry, "taskId"))
                    + " branch=" + Text(Field(entry, "branch")) + " path=" + Text(Field(entry, "path")) + " reason=" + Text(Field(entry, "reason")));
            return 0;
        }

        // CARD-2140 S3b-2. Records a stuck slot released; runner desktop also answers whether it freed the lease (Review 90496e19 N-2).
        private static int Record(WorkspaceSlotsOptions options, NightlyHost host, NightlyReportHttp http, IReadOnlyDictionary<string, string> headers)
        {
            var slot = options.Slots[0];
            var uri = options.Api + "/api/session-runners/" + Uri.EscapeDataString(options.Runner) + "/workspace-slots/" + slot + "/record-release";
            var body = new JsonObject
            {
                ["taskId"] = options.TargetTaskId, ["generation"] = options.Generation, ["reason"] = options.Reason, ["requester"] = options.Requester,
            };
            var line = "runner=" + options.Runner + " slot=" + slot + " generation=" + options.Generation + " task=" + options.TargetTaskId;
            JsonNode answer;
            try
            {
                answer = Post(http, uri, headers, body);
            }
            catch (Exception e)
            {
                host.Out.WriteLine(line + " failed: " + e.Message);
                return 1;
            }
            var runnerRelease = Text(Field(answer, "runnerRelease"));
            host.Out.WriteLine(line + " recorded" + (runnerRelease.Length > 0 ? " runnerRelease=" + runnerRelease : ""));
            return runnerRelease.Length == 0 || runnerRelease == "not_held" || runnerRelease.StartsWith("released", StringComparison.Ordinal)
                || runnerRelease.StartsWith("already_free", StringComparison.Ordinal) || runnerRelease.StartsWith("quarantined", StringComparison.Ordinal) ? 0 : 1;
        }

        private static JsonNode[] Items(JsonNode node) => node is JsonArray items ? items.ToArray() : Array.Empty<JsonNode>();

        // Invoke-RestMethod: the parsed answer; a non-2xx answer throws with its status and body.
        private static int ReleaseTerminal(WorkspaceSlotsOptions options, NightlyHost host, NightlyReportHttp http,
            IReadOnlyDictionary<string, string> headers)
        {
            var slot = options.Slots.Single();
            var uri = options.Api + "/api/session-runners/" + Uri.EscapeDataString(options.Runner)
                + "/workspace-slots/" + slot + "/release-terminal";
            var body = new JsonObject
            {
                ["taskId"] = options.TargetTaskId, ["generation"] = options.Generation, ["revision"] = options.Revision,
                ["reason"] = options.Reason, ["requester"] = options.Requester,
            };
            // Do not echo exception text, response details or credentials.
            var outcome = "unknown";
            try
            {
                var response = http("POST", uri, headers, OperatorApi.Json(body));
                var answer = JsonNode.Parse(response.Body);
                if (response.Status == 200 && Text(Field(answer, "runnerId")) == options.Runner
                    && Text(Field(answer, "slotId")) == slot && Field(answer, "generation")?.GetValue<int>() == options.Generation
                    && Field(answer, "taskId")?.GetValue<Guid>() == options.TargetTaskId
                    && Field(answer, "revision")?.GetValue<Guid>() == options.Revision
                    && Text(Field(answer, "outcome")) is "released" or "quarantined")
                    outcome = Text(Field(answer, "outcome"));
                else if (response.Status == 409)
                    outcome = "held reason=" + TerminalSlotRelease.RefusalCode(Text(Field(answer, "code")));
            }
            catch (Exception) { host.Error.WriteLine("Terminal release could not be confirmed."); }
            host.Out.WriteLine("slot=" + slot + " generation=" + options.Generation + " task=" + options.TargetTaskId + " outcome=" + outcome);
            return outcome == "released" ? 0 : 1;
        }

        private static JsonNode Post(NightlyReportHttp http, string uri, IReadOnlyDictionary<string, string> headers, JsonObject body)
        {
            var answer = http("POST", uri, headers, OperatorApi.Json(body));
            if (!OperatorApi.Succeeded(answer)) throw new InvalidOperationException(OperatorApi.Failure(answer));
            return string.IsNullOrWhiteSpace(answer.Body) ? null : JsonNode.Parse(answer.Body);
        }

        private static JsonNode Field(JsonNode node, string name) => node is JsonObject fields ? fields[name] : null;

        private static string Text(JsonNode node)
        {
            if (node == null) return "";
            if (node is JsonValue value && value.GetValueKind() == JsonValueKind.String) return value.GetValue<string>();
            return node.ToJsonString();
        }
    }
}
