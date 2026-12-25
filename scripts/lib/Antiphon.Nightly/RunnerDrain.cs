// CARD-0727: drain, clear, retire or read the status of a phone-home runner. It replaced scripts/runner-drain.ps1 (deleted
// 2026-11-23, unit 21 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md); the CLI runs it as
// `antiphon-scripts runner-drain <status|drain|clear|retire> [--runner-id server2] ...`.
//
//   runner-drain status [--runner-id server2]
//   runner-drain drain  --reason "why" [--runner-id server2] [--redirect-to server2-temp] [--retire-when-idle]
//   runner-drain clear  --reason "why" [--runner-id server2]
//   runner-drain retire --reason "why" --runner-id <runnerId> --confirm <runnerId> [--allow-younger] [--expendable]
//   runner-drain retire --reason "why" --runner-id <runnerId> --confirm <runnerId> --apply <operation-id>
//
// CARD-2436 D-7: retire has no default runner id. Without --apply it is a preview: the server returns the census (each
// live session, its age, server=known or server=absent, whether the reset is admitted) and a one-time operation id, and
// nothing is killed. --apply <operation-id> applies that preview (900 s, once). --allow-younger and --expendable are preview
// choices: --allow-younger records the exception to the 24-hour floor, --expendable is the operator expendable admission
// (Blocked and AlwaysOn sessions at least a day old are included).
//
// drain, clear and retire send the operator token from the owner-only file the server creates at startup (the CLI passes
// ANTIPHON_OPERATOR_TOKEN_FILE, else the server's default path); the token is never printed. The task token
// (ANTIPHON_TASK_TOKEN) is sent when set. A status that is not HTTP 200, including 404, is not eligible. The answer's body is
// printed (or "HTTP 200" when it has none). Exit 0 done; 1 not eligible, a failed request or the token file (one stderr line);
// usage errors are NightlyUsageException (the CLI's exit 2). Plain C#: no PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>The runner-drain command's options (runner-drain.ps1 &lt;verb&gt; -RunnerId -Reason -RedirectTo -RetireWhenIdle -Confirm).</summary>
    public sealed class RunnerDrainOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "runner-drain <status|drain|clear|retire> [--runner-id server2] [--reason <why>] [--redirect-to <runner>] [--retire-when-idle] [--confirm <runnerId>] [--apply <operation-id>] [--allow-younger] [--expendable]";

        private static readonly string[] Verbs = { "status", "drain", "clear", "retire" };

        /// <summary>status, drain, clear or retire.</summary>
        public string Verb { get; init; } = "status";

        /// <summary>The runner.</summary>
        public string RunnerId { get; init; } = "server2";

        /// <summary>Why (drain, clear and retire require it).</summary>
        public string Reason { get; init; } = "";

        /// <summary>drain: where new work goes meanwhile; empty: nowhere named.</summary>
        public string RedirectTo { get; init; } = "";

        /// <summary>drain: retire the runner once it is idle.</summary>
        public bool RetireWhenIdle { get; init; }

        /// <summary>retire: the runner id again.</summary>
        public string Confirm { get; init; } = "";

        /// <summary>retire: the previewed operation id to apply; empty: preview.</summary>
        public string Apply { get; init; } = "";

        /// <summary>retire preview: record the exception to the 24-hour floor.</summary>
        public bool AllowYounger { get; init; }

        /// <summary>retire preview: the operator expendable admission.</summary>
        public bool Expendable { get; init; }

        /// <summary>The API base (ANTIPHON_API), without a trailing slash.</summary>
        public string Api { get; init; } = OperatorApi.DefaultApi;

        /// <summary>The task token (ANTIPHON_TASK_TOKEN); empty: no task token header.</summary>
        public string TaskToken { get; init; } = "";

        /// <summary>The operator token file.</summary>
        public string OperatorTokenFile { get; init; } = "";

        /// <summary>
        /// The verb and the flags after the command name; the API, the task token and the token file come from the CLI. A
        /// verb outside the four, or a missing reason or confirmation, is a NightlyUsageException.
        /// </summary>
        public static RunnerDrainOptions Parse(IReadOnlyList<string> arguments, string api, string taskToken, string operatorTokenFile)
        {
            var verb = arguments != null && arguments.Count > 0 ? arguments[0] ?? "" : "";
            if (!Verbs.Contains(verb, StringComparer.Ordinal)) throw new NightlyUsageException("the first argument is the verb: status, drain, clear or retire, not '" + verb + "'");
            var flags = NightlyArgs.Parse(arguments.Skip(1).ToArray(), new[] { "--runner-id", "--reason", "--redirect-to", "--confirm", "--apply" },
                new[] { "--retire-when-idle", "--allow-younger", "--expendable" });
            var runnerId = flags.Value("--runner-id", "");
            if (verb == "retire" && string.IsNullOrWhiteSpace(runnerId)) throw new NightlyUsageException("retire requires --runner-id (it has no default)");
            if (verb != "retire" && (flags.Has("--apply") || flags.Switch("--allow-younger") || flags.Switch("--expendable")))
                throw new NightlyUsageException("--apply, --allow-younger and --expendable apply only to retire");
            var options = new RunnerDrainOptions
            {
                Verb = verb,
                RunnerId = string.IsNullOrWhiteSpace(runnerId) ? "server2" : runnerId,
                Reason = flags.Value("--reason", ""),
                RedirectTo = flags.Value("--redirect-to", ""),
                RetireWhenIdle = flags.Switch("--retire-when-idle"),
                Confirm = flags.Value("--confirm", ""),
                Apply = flags.Value("--apply", ""),
                AllowYounger = flags.Switch("--allow-younger"),
                Expendable = flags.Switch("--expendable"),
                Api = OperatorApi.Base(api),
                TaskToken = taskToken ?? "",
                OperatorTokenFile = operatorTokenFile ?? "",
            };
            if (verb != "status" && string.IsNullOrWhiteSpace(options.Reason)) throw new NightlyUsageException(verb + " requires --reason");
            if (verb == "retire" && (string.IsNullOrWhiteSpace(options.Confirm) || !string.Equals(options.Confirm, options.RunnerId, StringComparison.OrdinalIgnoreCase)))
                throw new NightlyUsageException("retire requires --confirm equal to --runner-id");
            if (verb == "retire" && !string.IsNullOrWhiteSpace(options.Apply) && (options.AllowYounger || options.Expendable))
                throw new NightlyUsageException("--allow-younger and --expendable are preview choices; --apply takes only the operation id");
            return options;
        }
    }

    /// <summary>The runner drain (runner-drain.ps1).</summary>
    public static class RunnerDrain
    {
        /// <summary>Each request's deadline.</summary>
        public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(5);

        /// <summary>Runs the verb: the answer on host.Out; exit 0, or 1 after one line on host.Error.</summary>
        public static int Run(RunnerDrainOptions options, NightlyHost host, IFileSystem files, NightlyReportHttp http)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (files == null) throw new ArgumentNullException(nameof(files));
            if (http == null) throw new ArgumentNullException(nameof(http));
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(options.TaskToken)) headers[OperatorApi.TaskTokenHeader] = options.TaskToken;
            var runner = Uri.EscapeDataString(options.RunnerId);
            string path;
            JsonObject body = null;
            switch (options.Verb)
            {
                case "status":
                    path = "/api/session-runners/" + runner + "/status";
                    break;
                case "drain":
                    body = new JsonObject { ["reason"] = options.Reason, ["retireWhenIdle"] = options.RetireWhenIdle };
                    if (!string.IsNullOrWhiteSpace(options.RedirectTo)) body["redirectTo"] = options.RedirectTo;
                    path = "/api/session-runners/" + runner + "/drain";
                    break;
                case "clear":
                    body = new JsonObject { ["reason"] = options.Reason };
                    path = "/api/session-runners/" + runner + "/drain/clear";
                    break;
                case "retire":
                    body = new JsonObject { ["reason"] = options.Reason, ["confirmRunnerId"] = options.Confirm };
                    if (string.IsNullOrWhiteSpace(options.Apply))
                    {
                        body["dryRun"] = true;
                        body["allowYounger"] = options.AllowYounger;
                        body["admission"] = options.Expendable ? "operator-expendable" : "stale";
                    }
                    else
                    {
                        body["operationId"] = options.Apply.Trim();
                    }
                    path = "/api/session-runners/" + runner + "/retire";
                    break;
                default:
                    throw new NightlyUsageException("unknown verb '" + options.Verb + "'");
            }
            if (body != null)
            {
                var token = OperatorApi.ReadToken(files, options.OperatorTokenFile, out var refusal);
                if (token == null)
                {
                    host.Error.WriteLine(refusal);
                    return 1;
                }
                headers[OperatorApi.OperatorTokenHeader] = token;
            }

            NightlyReportHttpResponse answer;
            try
            {
                answer = http(body == null ? "GET" : "POST", options.Api + path, headers, body == null ? null : OperatorApi.Json(body));
            }
            catch (Exception e)
            {
                // A transport failure: no status. The exception text names the address, never a header.
                host.Error.WriteLine("Runner '" + options.RunnerId + "' request failed: " + e.Message);
                return 1;
            }
            if (answer.Status == 404 || (answer.Status >= 200 && answer.Status <= 299 && answer.Status != 200))
            {
                host.Error.WriteLine("Runner '" + options.RunnerId + "' is not eligible (HTTP " + answer.Status + ").");
                return 1;
            }
            if (answer.Status != 200)
            {
                var detail = (answer.Body ?? "").Trim();
                host.Error.WriteLine("Runner '" + options.RunnerId + "' request failed with HTTP " + answer.Status + "." + (detail.Length == 0 ? "" : " " + detail));
                return 1;
            }
            host.Out.WriteLine(string.IsNullOrWhiteSpace(answer.Body) ? "HTTP 200" : answer.Body);
            if (options.Verb == "retire" && string.IsNullOrWhiteSpace(options.Apply))
                host.Out.WriteLine("Preview only; nothing was killed. Operation " + PreviewOperationId(answer.Body)
                    + ". Apply within 900 s with: runner-drain retire --runner-id " + options.RunnerId + " --confirm " + options.Confirm
                    + " --reason <why> --apply <operation-id>");
            return 0;
        }

        private static string PreviewOperationId(string body)
        {
            try
            {
                return JsonNode.Parse(body ?? "")?["operationId"]?.GetValue<string>() ?? "unknown";
            }
            catch (System.Text.Json.JsonException)
            {
                return "unknown";
            }
        }
    }
}
