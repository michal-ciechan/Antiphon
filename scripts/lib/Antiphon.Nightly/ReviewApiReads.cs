// GitHub #167: read a review run or a review eval from a shell. The CLI runs them as `antiphon-scripts review-run <verb> ...` and
// `antiphon-scripts review-eval <verb> ...` (scripts/antiphon on sh, scripts\antiphon.cmd on Windows), beside review-run close.
//
//   review-run list [--status <s,...>] [--repo <owner/name>] [--stage <s>] [--q <text>] [--gate <kind>] [--active]
//                   [--eval <id>] [--suite <s>] [--case <c>] [--variant <v>]           GET /api/review-runs
//   review-run get <runId>                                                             GET /api/review-runs/{id}
//   review-run findings <runId> [--status <s>] [--dropped | --export]                  GET .../findings[/dropped|/export]
//   review-run trace <runId> [--format otlp|jsonl] [--sessions] [--content]            GET .../trace
//   review-run trace <runId> --execution <id> [--format f] [--attempt N] [--part p] [--content]
//                                                                                      GET .../executions/{e}/trace
//   review-run transcript <runId> --execution <id> [--task <taskId>]                   GET .../executions/{e}/transcripts
//   review-run transcript <runId> --execution <id> --part <p> --attempt N [--offset N] [--task <taskId>]
//                                                                                      GET .../transcripts/{part}
//   review-run artifacts <runId> --execution <id>                                      GET .../executions/{e}/artifacts
//   review-run artifacts <runId> --execution <id> --part <p> [--attempt N] [--offset N] [--limit N]
//                                                                                      GET .../artifacts/{part}
//   review-run output <runId> --execution <id>                                         GET .../executions/{e}/output
//   review-eval list [--suite <s>] [--variant <v>] [--limit N]                         GET /api/review-evals/runs
//   review-eval get <evalId> [--baseline <evalId>]                                     GET /api/review-evals/runs/{evalId}
//   review-eval diff <evalId> --baseline <evalId>                                      GET .../runs/{evalId}/trace-diff
//   review-eval diff --evals <a,b,c>                                                   GET /api/review-evals/compare/trace-diff
//   review-eval artifacts <evalId>                                                     GET .../runs/{evalId}/artifacts
//
// Auth is the API's: X-Antiphon-Task-Token from ANTIPHON_TASK_TOKEN, X-Antiphon-Api-Key from ANTIPHON_API_KEY (a BYOA key) and
// Authorization: Bearer from ANTIPHON_TOKEN, each sent only when set and never printed. The answer is printed as one compact
// JSON line (a jsonl trace as the server wrote it). Exit 0 read; 1 a failed request (one stderr line); usage errors are
// NightlyUsageException (the CLI's exit 2). ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>The credentials a review API call sends: a task token, a BYOA key and a bearer token, each optional.</summary>
    public sealed class ReviewApiAuth
    {
        /// <summary>The BYOA key header.</summary>
        public const string ApiKeyHeader = "X-Antiphon-Api-Key";

        /// <summary>ANTIPHON_TASK_TOKEN: sent as X-Antiphon-Task-Token.</summary>
        public string TaskToken { get; init; } = "";

        /// <summary>ANTIPHON_API_KEY: sent as X-Antiphon-Api-Key.</summary>
        public string ApiKey { get; init; } = "";

        /// <summary>ANTIPHON_TOKEN: sent as Authorization: Bearer.</summary>
        public string BearerToken { get; init; } = "";

        /// <summary>The three from the environment (a null reader reads none).</summary>
        public static ReviewApiAuth FromEnvironment(Func<string, string> variable) => new ReviewApiAuth
        {
            TaskToken = variable?.Invoke("ANTIPHON_TASK_TOKEN") ?? "",
            ApiKey = variable?.Invoke("ANTIPHON_API_KEY") ?? "",
            BearerToken = variable?.Invoke("ANTIPHON_TOKEN") ?? "",
        };

        /// <summary>The headers for the credentials that are set.</summary>
        public Dictionary<string, string> Headers()
        {
            var headers = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!string.IsNullOrWhiteSpace(TaskToken)) headers[OperatorApi.TaskTokenHeader] = TaskToken.Trim();
            if (!string.IsNullOrWhiteSpace(ApiKey)) headers[ApiKeyHeader] = ApiKey.Trim();
            if (!string.IsNullOrWhiteSpace(BearerToken)) headers["Authorization"] = "Bearer " + BearerToken.Trim();
            return headers;
        }
    }

    /// <summary>The review-run and review-eval read commands (GitHub #167).</summary>
    public static class ReviewApiReads
    {
        /// <summary>The review-run read verbs' usage line.</summary>
        public const string RunUsage = "review-run list|get|findings|trace|transcript|artifacts|output [<runId>] [--execution <id>] [flags]";

        /// <summary>The review-eval verbs' usage line.</summary>
        public const string EvalUsage = "review-eval list|get|diff|artifacts [<evalId>] [--baseline <evalId> | --evals <a,b,c>] [flags]";

        /// <summary>The request's deadline.</summary>
        public static readonly TimeSpan Deadline = TimeSpan.FromMinutes(2);

        private const string Runs = "/api/review-runs";
        private const string Evals = "/api/review-evals";

        /// <summary>The API path (with its query) a review-run read asks for; the arguments start at the verb.</summary>
        public static string RunPath(IReadOnlyList<string> arguments)
        {
            var verb = Verb(arguments, "review-run", "list, get, findings, trace, transcript, artifacts or output");
            switch (verb)
            {
                case "list":
                {
                    var flags = NightlyArgs.Parse(arguments.Skip(1).ToArray(),
                        new[] { "--status", "--repo", "--stage", "--q", "--gate", "--eval", "--suite", "--case", "--variant" }, new[] { "--active" });
                    var query = new List<string>();
                    foreach (var status in flags.List("--status")) query.Add("status=" + Escape(status));
                    foreach (var name in new[] { "repo", "stage", "q", "gate", "eval", "suite", "case", "variant" })
                        Add(query, name, flags.Value("--" + name, ""));
                    if (flags.Switch("--active")) query.Add("active=true");
                    return Runs + Query(query);
                }
                case "get":
                {
                    var run = RunId(arguments, verb);
                    NightlyArgs.Parse(arguments.Skip(2).ToArray(), Array.Empty<string>(), Array.Empty<string>());
                    return Runs + "/" + run;
                }
                case "findings":
                {
                    var run = RunId(arguments, verb);
                    var flags = NightlyArgs.Parse(arguments.Skip(2).ToArray(), new[] { "--status" }, new[] { "--dropped", "--export" });
                    if (flags.Switch("--dropped") && flags.Switch("--export")) throw new NightlyUsageException("use --dropped or --export, not both");
                    if (flags.Has("--status") && (flags.Switch("--dropped") || flags.Switch("--export")))
                        throw new NightlyUsageException("--status filters the findings list only, not --dropped or --export");
                    if (flags.Switch("--dropped")) return Runs + "/" + run + "/findings/dropped";
                    if (flags.Switch("--export")) return Runs + "/" + run + "/findings/export";
                    var query = new List<string>();
                    Add(query, "status", flags.Value("--status", ""));
                    return Runs + "/" + run + "/findings" + Query(query);
                }
                case "trace":
                {
                    var run = RunId(arguments, verb);
                    var flags = NightlyArgs.Parse(arguments.Skip(2).ToArray(), new[] { "--execution", "--format", "--attempt", "--part" },
                        new[] { "--sessions", "--content" });
                    var query = new List<string>();
                    Add(query, "format", flags.Value("--format", ""));
                    if (!flags.Has("--execution"))
                    {
                        if (flags.Has("--attempt") || flags.Has("--part")) throw new NightlyUsageException("--attempt and --part need --execution <id>");
                        if (flags.Switch("--sessions")) query.Add("sessions=true");
                        if (flags.Switch("--content")) query.Add("content=true");
                        return Runs + "/" + run + "/trace" + Query(query);
                    }
                    if (flags.Switch("--sessions")) throw new NightlyUsageException("--sessions is for the run's trace, not one execution's");
                    var execution = GuidText(flags.Required("--execution"), "the execution id");
                    if (flags.Has("--attempt")) query.Add("attempt=" + Positive(flags, "--attempt"));
                    Add(query, "part", flags.Value("--part", ""));
                    if (flags.Switch("--content")) query.Add("content=true");
                    return Runs + "/" + run + "/executions/" + execution + "/trace" + Query(query);
                }
                case "transcript":
                {
                    var run = RunId(arguments, verb);
                    var flags = NightlyArgs.Parse(arguments.Skip(2).ToArray(), new[] { "--execution", "--part", "--attempt", "--offset", "--task" },
                        Array.Empty<string>());
                    var execution = GuidText(flags.Required("--execution"), "the execution id");
                    var query = new List<string>();
                    if (flags.Has("--task")) query.Add("taskId=" + GuidText(flags.Required("--task"), "the task id"));
                    var root = Runs + "/" + run + "/executions/" + execution + "/transcripts";
                    if (!flags.Has("--part"))
                    {
                        if (flags.Has("--attempt") || flags.Has("--offset")) throw new NightlyUsageException("--attempt and --offset need --part <part>");
                        return root + Query(query);
                    }
                    if (!flags.Has("--attempt")) throw new NightlyUsageException("a transcript part needs --attempt <N>");
                    query.Insert(0, "attempt=" + Positive(flags, "--attempt"));
                    if (flags.Has("--offset")) query.Add("offset=" + NonNegative(flags, "--offset"));
                    return root + "/" + Escape(flags.Required("--part")) + Query(query);
                }
                case "artifacts":
                {
                    var run = RunId(arguments, verb);
                    var flags = NightlyArgs.Parse(arguments.Skip(2).ToArray(), new[] { "--execution", "--part", "--attempt", "--offset", "--limit" },
                        Array.Empty<string>());
                    if (!flags.Has("--execution"))
                        throw new NightlyUsageException("artifacts needs --execution <id>; the whole run's artifacts are a zip: GET " + Runs + "/" + run + "/artifacts.zip");
                    var execution = GuidText(flags.Required("--execution"), "the execution id");
                    var root = Runs + "/" + run + "/executions/" + execution + "/artifacts";
                    if (!flags.Has("--part"))
                    {
                        if (flags.Has("--attempt") || flags.Has("--offset") || flags.Has("--limit"))
                            throw new NightlyUsageException("--attempt, --offset and --limit need --part <part>");
                        return root;
                    }
                    var query = new List<string>();
                    if (flags.Has("--attempt")) query.Add("attempt=" + Positive(flags, "--attempt"));
                    if (flags.Has("--offset")) query.Add("offset=" + NonNegative(flags, "--offset"));
                    if (flags.Has("--limit")) query.Add("limit=" + Positive(flags, "--limit"));
                    return root + "/" + Escape(flags.Required("--part")) + Query(query);
                }
                case "output":
                {
                    var run = RunId(arguments, verb);
                    var flags = NightlyArgs.Parse(arguments.Skip(2).ToArray(), new[] { "--execution" }, Array.Empty<string>());
                    return Runs + "/" + run + "/executions/" + GuidText(flags.Required("--execution"), "the execution id") + "/output";
                }
                default:
                    throw new NightlyUsageException("the first argument is the verb: list, get, findings, trace, transcript, artifacts, output or close, not '" + verb + "'");
            }
        }

        /// <summary>The API path (with its query) a review-eval read asks for; the arguments start at the verb.</summary>
        public static string EvalPath(IReadOnlyList<string> arguments)
        {
            var verb = Verb(arguments, "review-eval", "list, get, diff or artifacts");
            switch (verb)
            {
                case "list":
                {
                    var flags = NightlyArgs.Parse(arguments.Skip(1).ToArray(), new[] { "--suite", "--variant", "--limit" }, Array.Empty<string>());
                    var query = new List<string>();
                    Add(query, "suite", flags.Value("--suite", ""));
                    Add(query, "variant", flags.Value("--variant", ""));
                    if (flags.Has("--limit")) query.Add("limit=" + Positive(flags, "--limit"));
                    return Evals + "/runs" + Query(query);
                }
                case "get":
                {
                    var id = EvalId(arguments, verb);
                    var flags = NightlyArgs.Parse(arguments.Skip(2).ToArray(), new[] { "--baseline" }, Array.Empty<string>());
                    var query = new List<string>();
                    Add(query, "baseline", flags.Value("--baseline", ""));
                    return Evals + "/runs/" + Escape(id) + Query(query);
                }
                case "diff":
                {
                    if (arguments.Count > 1 && arguments[1] == "--evals")
                    {
                        var many = NightlyArgs.Parse(arguments.Skip(1).ToArray(), new[] { "--evals" }, Array.Empty<string>()).List("--evals");
                        if (many.Count < 2) throw new NightlyUsageException("--evals names at least two evals: --evals a,b");
                        return Evals + "/compare/trace-diff?evals=" + string.Join(",", many.Select(Escape));
                    }
                    var id = EvalId(arguments, verb);
                    var flags = NightlyArgs.Parse(arguments.Skip(2).ToArray(), new[] { "--baseline" }, Array.Empty<string>());
                    return Evals + "/runs/" + Escape(id) + "/trace-diff?baseline=" + Escape(flags.Required("--baseline"));
                }
                case "artifacts":
                {
                    var id = EvalId(arguments, verb);
                    NightlyArgs.Parse(arguments.Skip(2).ToArray(), Array.Empty<string>(), Array.Empty<string>());
                    return Evals + "/runs/" + Escape(id) + "/artifacts";
                }
                default:
                    throw new NightlyUsageException("the first argument is the verb: list, get, diff or artifacts, not '" + verb + "'");
            }
        }

        /// <summary>GETs the path once: the answer on host.Out and exit 0, or 1 after one line on host.Error.</summary>
        public static int Run(string path, string api, ReviewApiAuth auth, NightlyHost host, NightlyReportHttp http)
        {
            if (path == null) throw new ArgumentNullException(nameof(path));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (http == null) throw new ArgumentNullException(nameof(http));

            NightlyReportHttpResponse answer;
            try
            {
                answer = http("GET", OperatorApi.Base(api) + path, (auth ?? new ReviewApiAuth()).Headers(), null);
            }
            catch (Exception e)
            {
                // A transport failure: no status. The exception text names the address, never a header.
                host.Error.WriteLine("Antiphon GET " + path + " failed: " + e.Message);
                return 1;
            }
            if (!OperatorApi.Succeeded(answer))
            {
                host.Error.WriteLine("Antiphon GET " + path + " failed: " + OperatorApi.Failure(answer));
                return 1;
            }

            var body = answer.Body ?? "";
            JsonNode parsed = null;
            var json = false;
            try
            {
                parsed = body.Trim().Length == 0 ? null : JsonNode.Parse(body);
                json = parsed != null;
            }
            catch (System.Text.Json.JsonException)
            {
                // A jsonl trace (or another text answer) is printed as the server wrote it.
            }
            host.Out.WriteLine(json ? OperatorApi.Json(parsed) : body.TrimEnd('\r', '\n'));
            return 0;
        }

        private static string Verb(IReadOnlyList<string> arguments, string command, string verbs)
        {
            var verb = arguments != null && arguments.Count > 0 ? arguments[0] ?? "" : "";
            if (verb.Length == 0) throw new NightlyUsageException(command + " needs a verb: " + verbs);
            return verb;
        }

        private static string RunId(IReadOnlyList<string> arguments, string verb)
        {
            if (arguments.Count < 2 || arguments[1] == null || arguments[1].StartsWith("--", StringComparison.Ordinal))
                throw new NightlyUsageException(verb + " needs the run id: review-run " + verb + " <runId>");
            return GuidText(arguments[1], "the run id");
        }

        private static string EvalId(IReadOnlyList<string> arguments, string verb)
        {
            if (arguments.Count < 2 || string.IsNullOrWhiteSpace(arguments[1]) || arguments[1].StartsWith("--", StringComparison.Ordinal))
                throw new NightlyUsageException(verb + " needs the eval id: review-eval " + verb + " <evalId>");
            return arguments[1].Trim();
        }

        private static string GuidText(string value, string what)
        {
            if (!System.Guid.TryParse(value, out var id)) throw new NightlyUsageException(what + " must be a GUID, not '" + value + "'");
            return id.ToString("D");
        }

        private static int Positive(NightlyArgs flags, string flag)
        {
            var value = flags.Int(flag, 0);
            if (value < 1) throw new NightlyUsageException(flag + " must be 1 or more");
            return value;
        }

        private static int NonNegative(NightlyArgs flags, string flag)
        {
            var value = flags.Int(flag, 0);
            if (value < 0) throw new NightlyUsageException(flag + " must be 0 or more");
            return value;
        }

        private static void Add(List<string> query, string name, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) query.Add(name + "=" + Escape(value.Trim()));
        }

        private static string Query(List<string> query) => query.Count == 0 ? "" : "?" + string.Join("&", query);

        private static string Escape(string value) => Uri.EscapeDataString(value ?? "");
    }
}
