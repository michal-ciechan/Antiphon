// CARD-0057: read and write clock-driven prompt and card schedules from a shell, without composing HTTP by hand. It replaced
// scripts/schedule.ps1 (deleted 2026-11-23, unit 24 of docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md); the CLI
// runs it as `antiphon-scripts schedule <verb> [...]` (scripts/antiphon schedule on sh, scripts\antiphon.cmd on Windows).
//
//   schedule list    [--agent <id|slug|name>] [--card <card>] [--json]
//   schedule get     <id> [--json]
//   schedule preview [--agent a] [--name n] [--prompt s | --prompt-file p] [--repeat Once|Interval|Daily] [--fire-at utc]
//                    [--every-minutes n] [--at-local HH:mm] [--days-of-week mask] [--time-zone id] [--when-target-down w]
//                    [--by who] [--card id --to Backlog|InProgress|Review [--start None|Release|Spawn] [--accept-spend]] [--json]
//   schedule new     --name n (--agent a [--prompt s | --prompt-file p] | --card id --to InProgress [--start ...]) ... [--json]
//   schedule enable|disable|remove|fire <id>
//
// The id may also be given as --id. --agent defaults to the agent the CLI passes in (ANTIPHON_AGENT_ID), so a standing agent
// can schedule itself in one line; a pool delegate is refused by the server, which names the candidates. --card takes
// CARD-nnnn, card-51, #51, 51 or the guid, resolved by the server; a 409 lists every candidate. new prints the preview
// first and refuses a schedule that would spend (start a session) without --accept-spend. Long prompt text comes from
// --prompt-file (read as UTF-8). Times are printed as the server wrote them. The task token (ANTIPHON_TASK_TOKEN) is sent
// when set, never printed. Exit 0 done; 1 a refused value, an unacknowledged spend or a failed request (one stderr line;
// a problem answer adds its code, field errors and candidates); usage errors are NightlyUsageException (the CLI's exit 2).
// GitHub #185: --in 30m (or 2h, 1h30m, 1d, 45) is a one-off that many minutes from now; --agent self is the caller's own
// agent (ANTIPHON_AGENT_ID, else the server resolves it from the token); --wait-for-idle waits for the agent's next idle
// moment after the time; --skip-if-active skips the fire when the session had activity since the schedule was made;
// --on <event> [--subject s] [--filter f] [--once] waits for an event instead of a time (GET /api/schedules/triggers lists
// them; the prompt may use {{task.result}} and the like); --hand-over passes the schedule on when its creating task finishes
// or key is revoked; --name is optional (the server names it). Like the review read commands, a BYOA key in ANTIPHON_API_KEY
// is sent as X-Antiphon-Api-Key and ANTIPHON_TOKEN as Authorization: Bearer, each only when set and never printed.
// Plain C#: no PowerShell types. ASCII only.
#nullable disable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>The schedule command's options (schedule.ps1 &lt;verb&gt; [&lt;id&gt;] and its flags).</summary>
    public sealed class ScheduleCliOptions
    {
        /// <summary>The CLI's usage line.</summary>
        public const string Usage = "schedule <list [--agent a] [--card c] [--json] | get <id> [--json] | preview|new [--name n] [--agent a] [--prompt s | --prompt-file p]"
            + " [--repeat Once|Interval|Daily] [--fire-at utc] [--every-minutes n] [--at-local HH:mm] [--days-of-week mask] [--time-zone id] [--when-target-down w]"
            + " [--by who] [--card c --to Backlog|InProgress|Review] [--start None|Release|Spawn] [--delegate --role R [--kind K] [--model M] [--worktree] [--runner r]"
            + " [--scope s] [--base-ref ref] --directory d [--skip-if-previous-open]] [--review-run --repo owner/name (--pr n | --base ref [--head ref]) [--host GitHub|Local] [--workflow-revision id] [--dry-run] [--skip-if-previous-open]] [--accept-spend] [--json]"
            + " | edit <id> [--name n] [--prompt s | --prompt-file p] [--repeat ...] [--fire-at utc | --in 30m] [--every-minutes n] [--at-local HH:mm] [--days-of-week mask] [--time-zone id] [--accept-spend] [--json]"
            + " | enable <id> [--accept-spend] | disable|remove|fire <id>>"
            + " (GitHub #185: new/preview also take --in 30m, --agent self, --wait-for-idle, --skip-if-active, --on <event> [--subject s] [--filter f] [--once], --hand-over;"
            + " list takes --kind k and --owner login)";

        private static readonly string[] Verbs = { "list", "get", "preview", "new", "edit", "enable", "disable", "remove", "fire" };
        private static readonly string[] Valued =
        {
            "--id", "--agent", "--name", "--prompt", "--prompt-file", "--repeat", "--fire-at", "--every-minutes", "--at-local", "--days-of-week", "--time-zone",
            "--when-target-down", "--by", "--card", "--to", "--start",
            "--role", "--kind", "--model", "--runner", "--scope", "--base-ref", "--directory",
            "--repo", "--host", "--pr", "--base", "--head", "--workflow-revision",
            "--in", "--on", "--subject", "--filter", "--owner",
        };
        private static readonly string[] Switches =
        {
            "--accept-spend", "--json", "--delegate", "--worktree", "--skip-if-previous-open", "--review-run", "--dry-run",
            "--wait-for-idle", "--skip-if-active", "--once", "--hand-over",
        };
        private static readonly string[] CreateFlags =
        {
            "--agent", "--name", "--prompt", "--prompt-file", "--repeat", "--fire-at", "--every-minutes", "--at-local", "--days-of-week", "--time-zone",
            "--when-target-down", "--by", "--card", "--to", "--start", "--accept-spend", "--json",
            "--delegate", "--role", "--kind", "--model", "--worktree", "--runner", "--scope", "--base-ref", "--directory", "--skip-if-previous-open",
            "--review-run", "--repo", "--host", "--pr", "--base", "--head", "--workflow-revision", "--dry-run",
            "--in", "--wait-for-idle", "--skip-if-active", "--on", "--subject", "--filter", "--once", "--hand-over",
        };
        private static readonly string[] EditFlags =
        {
            "--id", "--name", "--prompt", "--prompt-file", "--repeat", "--fire-at", "--every-minutes", "--at-local", "--days-of-week", "--time-zone", "--json",
            "--accept-spend", "--in",
        };

        // An event schedule is --on <event>; --repeat names only the clocks.
        private static readonly string[] Repeats = { "Once", "Interval", "Daily" };
        private static readonly string[] Kinds = { "Prompt", "Card", "Delegate", "ReviewRun" };
        private static readonly string[] Events =
        {
            "CardStatusChanged", "TaskFinished", "TaskFailed", "ReviewRunFinished", "ReviewGateOpened", "AskAnswered", "AskExpired", "PrPushed",
        };
        private static readonly Regex Duration = new Regex(@"^\s*(?:(\d+)d)?\s*(?:(\d+)h)?\s*(?:(\d+)m?)?\s*$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
        private static readonly string[] Targets = { "Backlog", "InProgress", "Review" };
        private static readonly string[] Starts = { "None", "Release", "Spawn" };

        /// <summary>The verb.</summary>
        public string Verb { get; init; } = "list";

        /// <summary>GitHub #98: a Delegate schedule; the prompt is the task goal, --name its title.</summary>
        public bool Delegate { get; init; }

        /// <summary>GitHub #69: a ReviewRun schedule: a PR (--pr) or a Local commit range (--base, --head), optionally a revision and a dry run.</summary>
        public bool ReviewRun { get; init; }
        public string Repo { get; init; } = "";
        public string Host { get; init; } = "";
        public int Pr { get; init; }
        public string Base { get; init; } = "";
        public string Head { get; init; } = "";
        public string WorkflowRevision { get; init; } = "";
        public bool DryRun { get; init; }
        public string Role { get; init; } = "";
        public string Kind { get; init; } = "";
        public string Model { get; init; } = "";
        public bool Worktree { get; init; }
        public string Runner { get; init; } = "";
        public string Scope { get; init; } = "";
        public string BaseRef { get; init; } = "";
        public string Directory { get; init; } = "";
        public bool SkipIfPreviousOpen { get; init; }

        /// <summary>Whether --repeat was given (edit changes it only then).</summary>
        public bool RepeatGiven { get; init; }

        /// <summary>GitHub #185: --in, in minutes from now; 0: not given.</summary>
        public int InMinutes { get; init; }

        /// <summary>GitHub #185: claim only while the agent is idle.</summary>
        public bool WaitForIdle { get; init; }

        /// <summary>GitHub #185: skip the fire when the session had activity since the schedule was made.</summary>
        public bool SkipIfActive { get; init; }

        /// <summary>GitHub #185: the event an event schedule waits for (--on); empty: a time schedule.</summary>
        public string On { get; init; } = "";

        /// <summary>GitHub #185: the event's subject (card, task, run, ask or owner/repo#N).</summary>
        public string Subject { get; init; } = "";

        /// <summary>GitHub #185: the event filter (a status, or field=value).</summary>
        public string Filter { get; init; } = "";

        /// <summary>GitHub #185: disable after the first event fire.</summary>
        public bool Once { get; init; }

        /// <summary>GitHub #185: hand the schedule over when its creating task finishes or key is revoked.</summary>
        public bool HandOver { get; init; }

        /// <summary>GitHub #185: list filters.</summary>
        public string ListKind { get; init; } = "";
        public string Owner { get; init; } = "";

        /// <summary>GitHub #185: the task token, BYOA key (ANTIPHON_API_KEY) and bearer token sent; null: the task token only.</summary>
        public ReviewApiAuth Auth { get; init; }

        /// <summary>get, enable, disable, remove, fire: the schedule.</summary>
        public string Id { get; init; } = "";

        /// <summary>The agent reference as given, else the CLI's ANTIPHON_AGENT_ID; empty: none.</summary>
        public string Agent { get; init; } = "";

        /// <summary>The schedule's name.</summary>
        public string Name { get; init; } = "";

        /// <summary>The prompt text given inline.</summary>
        public string Prompt { get; init; } = "";

        /// <summary>The file holding the prompt text.</summary>
        public string PromptFile { get; init; } = "";

        /// <summary>Once, Interval or Daily.</summary>
        public string Repeat { get; init; } = "Once";

        /// <summary>Once: when, as given.</summary>
        public string FireAt { get; init; } = "";

        /// <summary>Interval: minutes between fires; 0: not given.</summary>
        public int EveryMinutes { get; init; }

        /// <summary>Daily: the local time (HH:mm).</summary>
        public string AtLocal { get; init; } = "";

        /// <summary>Daily: the day mask; 0: every day.</summary>
        public int DaysOfWeek { get; init; }

        /// <summary>The time zone id; empty: the server's.</summary>
        public string TimeZone { get; init; } = "";

        /// <summary>What to do when the target is down; empty: the server's default.</summary>
        public string WhenTargetDown { get; init; } = "";

        /// <summary>Who creates it; empty: the server's default.</summary>
        public string By { get; init; } = "";

        /// <summary>The card (a card schedule; list: the filter).</summary>
        public string Card { get; init; } = "";

        /// <summary>A card schedule's target status.</summary>
        public string To { get; init; } = "";

        /// <summary>A card schedule's start: None, Release or Spawn.</summary>
        public string Start { get; init; } = "None";

        /// <summary>Accept a schedule that would start a session.</summary>
        public bool AcceptSpend { get; init; }

        /// <summary>Print the answers as JSON.</summary>
        public bool Json { get; init; }

        /// <summary>The API base (ANTIPHON_API), without a trailing slash.</summary>
        public string Api { get; init; } = OperatorApi.DefaultApi;

        /// <summary>The task token (ANTIPHON_TASK_TOKEN); empty: none.</summary>
        public string TaskToken { get; init; } = "";

        /// <summary>
        /// The verb, the id (positional or --id) and the flags; the API, the task token and the default agent
        /// (ANTIPHON_AGENT_ID) come from the CLI. A missing verb or id, an id given twice, a value outside a flag's choices, a
        /// count that is not an integer, new without --name, or a flag the verb does not take is a NightlyUsageException.
        /// </summary>
        public static ScheduleCliOptions Parse(IReadOnlyList<string> arguments, string api, string taskToken, string agentId, ReviewApiAuth auth = null)
        {
            var verb = BoardCli.Verb(arguments, Verbs, null, out var rest);
            var positional = BoardCli.Positional(rest);
            var flags = NightlyArgs.Parse(rest, Valued, Switches);
            var declared = Valued.Concat(Switches).ToArray();
            if (positional != null && flags.Has("--id")) throw new NightlyUsageException("give the id once, not as an argument and --id");
            var id = positional ?? flags.Value("--id", "");
            switch (verb)
            {
                case "list":
                    BoardCli.Only(flags, verb, declared, new[] { "--agent", "--card", "--json", "--kind", "--owner" });
                    if (positional != null) throw new NightlyUsageException("list takes no id");
                    break;
                case "get":
                    BoardCli.Only(flags, verb, declared, new[] { "--id", "--json" });
                    break;
                case "preview":
                case "new":
                    BoardCli.Only(flags, verb, declared, CreateFlags);
                    if (positional != null) throw new NightlyUsageException(verb + " takes no id");
                    // GitHub #185: --name is optional; the server names the schedule from its timing and prompt.
                    if (flags.Has("--in") && (flags.Has("--fire-at") || flags.Has("--repeat") && flags.Value("--repeat", "") != "Once"))
                        throw new NightlyUsageException("--in is a one-off: give it without --fire-at or another --repeat");
                    if (flags.Has("--on") && (flags.Has("--in") || flags.Has("--repeat") || flags.Has("--fire-at")))
                        throw new NightlyUsageException("--on waits for an event: give it without --in, --repeat or --fire-at");
                    break;
                case "edit":
                    BoardCli.Only(flags, verb, declared, EditFlags);
                    break;
                case "enable":
                    // CARD-2193: enabling a Delegate schedule again needs a fresh acceptance.
                    BoardCli.Only(flags, verb, declared, new[] { "--id", "--accept-spend" });
                    break;
                default:
                    BoardCli.Only(flags, verb, declared, new[] { "--id" });
                    break;
            }
            if ((verb == "get" || verb == "edit" || verb == "enable" || verb == "disable" || verb == "remove" || verb == "fire") && string.IsNullOrWhiteSpace(id))
                throw new NightlyUsageException(verb + " requires the schedule id");
            var agent = flags.Value("--agent", "");
            // GitHub #185: "self" is the caller's own agent; without ANTIPHON_AGENT_ID the server resolves it from the token.
            if (string.Equals(agent.Trim(), "self", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(agentId)) agent = agentId;
            return new ScheduleCliOptions
            {
                Verb = verb,
                Id = id,
                Agent = string.IsNullOrWhiteSpace(agent) ? agentId ?? "" : agent,
                InMinutes = flags.Has("--in") ? Minutes(flags.Value("--in", "")) : 0,
                WaitForIdle = flags.Switch("--wait-for-idle"),
                SkipIfActive = flags.Switch("--skip-if-active"),
                On = BoardCli.Choice("--on", flags.Value("--on"), Events) ?? "",
                Subject = flags.Value("--subject", ""),
                Filter = flags.Value("--filter", ""),
                Once = flags.Switch("--once"),
                HandOver = flags.Switch("--hand-over"),
                ListKind = verb == "list" ? BoardCli.Choice("--kind", flags.Value("--kind"), Kinds) ?? "" : "",
                Owner = flags.Value("--owner", ""),
                Auth = auth,
                Name = flags.Value("--name", ""),
                Prompt = flags.Value("--prompt", ""),
                PromptFile = flags.Value("--prompt-file", ""),
                Repeat = BoardCli.Choice("--repeat", flags.Value("--repeat"), Repeats) ?? "Once",
                FireAt = flags.Value("--fire-at", ""),
                EveryMinutes = flags.Int("--every-minutes", 0),
                AtLocal = flags.Value("--at-local", ""),
                DaysOfWeek = flags.Int("--days-of-week", 0),
                TimeZone = flags.Value("--time-zone", ""),
                WhenTargetDown = flags.Value("--when-target-down", ""),
                By = flags.Value("--by", ""),
                Card = flags.Value("--card", ""),
                To = BoardCli.Choice("--to", flags.Value("--to"), Targets) ?? "",
                Start = BoardCli.Choice("--start", flags.Value("--start"), Starts) ?? "None",
                AcceptSpend = flags.Switch("--accept-spend"),
                Delegate = flags.Switch("--delegate"),
                ReviewRun = flags.Switch("--review-run"),
                Repo = flags.Value("--repo", ""),
                Host = flags.Value("--host", ""),
                Pr = flags.Int("--pr", 0),
                Base = flags.Value("--base", ""),
                Head = flags.Value("--head", ""),
                WorkflowRevision = flags.Value("--workflow-revision", ""),
                DryRun = flags.Switch("--dry-run"),
                Role = flags.Value("--role", ""),
                Kind = flags.Value("--kind", ""),
                Model = flags.Value("--model", ""),
                Worktree = flags.Switch("--worktree"),
                Runner = flags.Value("--runner", ""),
                Scope = flags.Value("--scope", ""),
                BaseRef = flags.Value("--base-ref", ""),
                Directory = flags.Value("--directory", ""),
                SkipIfPreviousOpen = flags.Switch("--skip-if-previous-open"),
                RepeatGiven = flags.Has("--repeat"),
                Json = flags.Switch("--json"),
                Api = OperatorApi.Base(api),
                TaskToken = taskToken ?? "",
            };
        }

        /// <summary>GitHub #185: --in as minutes: 30m, 2h, 1h30m, 1d, or a bare number of minutes; 1 to 43200 (30 days).</summary>
        public static int Minutes(string text)
        {
            var match = Duration.Match(text ?? "");
            if (!match.Success || string.IsNullOrWhiteSpace(text) || (!match.Groups[1].Success && !match.Groups[2].Success && !match.Groups[3].Success))
                throw new NightlyUsageException("--in expects a duration such as 30m, 2h, 1h30m or 1d, not '" + text + "'");
            long minutes = 0;
            if (match.Groups[1].Success) minutes += long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 1440;
            if (match.Groups[2].Success) minutes += long.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture) * 60;
            if (match.Groups[3].Success) minutes += long.Parse(match.Groups[3].Value, CultureInfo.InvariantCulture);
            if (minutes < 1 || minutes > 43200) throw new NightlyUsageException("--in must be 1 minute to 30 days, not '" + text + "'");
            return (int)minutes;
        }
    }

    /// <summary>The schedule list, get, preview, create, enable, disable, remove and fire (schedule.ps1).</summary>
    public static class ScheduleCli
    {
        private static readonly Regex AgentGuid = new Regex("^[0-9a-fA-F-]{36}$", RegexOptions.CultureInvariant);

        /// <summary>Runs the verb: the answer on host.Out; exit 0, or 1 after one line on host.Error.</summary>
        public static int Run(ScheduleCliOptions options, NightlyHost host, IFileSystem files, NightlyReportHttp http)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            if (files == null) throw new ArgumentNullException(nameof(files));
            if (http == null) throw new ArgumentNullException(nameof(http));
            // GitHub #185: the BYOA key and bearer token too, like the review read commands; the task token alone without them.
            var headers = options.Auth != null ? options.Auth.Headers() : BoardCli.Headers(options.TaskToken);
            var route = "/api/schedules/" + Uri.EscapeDataString(options.Id);
            JsonNode answer;
            string failure;
            switch (options.Verb)
            {
                case "list":
                {
                    var query = new List<string>();
                    if (AgentGuid.IsMatch(options.Agent)) query.Add("agentId=" + options.Agent);
                    if (!string.IsNullOrWhiteSpace(options.Card)) query.Add("cardId=" + Uri.EscapeDataString(options.Card.Trim()));
                    if (!string.IsNullOrWhiteSpace(options.ListKind)) query.Add("kind=" + options.ListKind);
                    if (!string.IsNullOrWhiteSpace(options.Owner)) query.Add("owner=" + Uri.EscapeDataString(options.Owner.Trim()));
                    var path = "/api/schedules" + (query.Count > 0 ? "?" + string.Join("&", query) : "");
                    if (!BoardCli.Send(http, options.Api, "GET", path, headers, null, out answer, out failure)) return BoardCli.Refuse(host, failure);
                    if (options.Json) host.Out.WriteLine(OperatorApi.Pretty(answer));
                    else
                        foreach (var row in BoardCli.Items(BoardCli.Get(answer, "schedules"))) host.Out.WriteLine(ScheduleLine(row));
                    return 0;
                }
                case "get":
                {
                    if (!BoardCli.Send(http, options.Api, "GET", route, headers, null, out answer, out failure)) return BoardCli.Refuse(host, failure);
                    if (options.Json)
                    {
                        host.Out.WriteLine(OperatorApi.Pretty(answer));
                        return 0;
                    }
                    host.Out.WriteLine(ScheduleLine(answer));
                    foreach (var fire in BoardCli.Items(BoardCli.Get(answer, "fires")))
                        host.Out.WriteLine("  fire #" + T(fire, "fireNumber") + "  " + T(fire, "outcome") + "  " + T(fire, "detail"));
                    return 0;
                }
                case "preview":
                case "new":
                {
                    var body = CreateBody(options, files, out var refusal);
                    if (body == null) return BoardCli.Refuse(host, refusal);
                    var text = OperatorApi.Json(body);
                    if (!BoardCli.Send(http, options.Api, "POST", "/api/schedules/preview", headers, text, out var preview, out failure)) return BoardCli.Refuse(host, failure);
                    if (options.Verb == "preview")
                    {
                        if (options.Json) host.Out.WriteLine(OperatorApi.Pretty(preview));
                        else WritePreview(host, preview);
                        return 0;
                    }
                    if (!options.Json) WritePreview(host, preview);
                    var spend = T(preview, "spend");
                    if (spend.Length > 0 && spend != "none" && !options.AcceptSpend)
                        return BoardCli.Refuse(host, "This schedule would start a session (spend=" + spend + "). Re-run with --accept-spend after reading the preview.");
                    if (!BoardCli.Send(http, options.Api, "POST", "/api/schedules", headers, text, out answer, out failure)) return BoardCli.Refuse(host, failure);
                    if (options.Json)
                    {
                        host.Out.WriteLine(OperatorApi.Pretty(answer));
                        return 0;
                    }
                    host.Out.WriteLine("created " + T(answer, "id"));
                    host.Out.WriteLine(ScheduleLine(answer));
                    return 0;
                }
                case "edit":
                {
                    // GitHub #98: only the given fields change. A Delegate schedule's prompt is its task goal.
                    if (!BoardCli.Send(http, options.Api, "GET", route, headers, null, out var current, out failure)) return BoardCli.Refuse(host, failure);
                    var patch = new JsonObject { ["concurrencyToken"] = BoardCli.Get(current, "concurrencyToken")?.DeepClone() };
                    if (!string.IsNullOrWhiteSpace(options.Name)) patch["name"] = options.Name;
                    var prompt = ReadPrompt(options, files, out var promptRefusal);
                    if (promptRefusal != null) return BoardCli.Refuse(host, promptRefusal);
                    if (!string.IsNullOrEmpty(prompt))
                    {
                        if (T(current, "kind") == "Delegate" && BoardCli.Get(current, "delegate") is JsonObject task)
                        {
                            var edited = (JsonObject)task.DeepClone();
                            edited["goal"] = prompt;
                            patch["delegate"] = edited;
                        }
                        else patch["promptText"] = prompt;
                    }
                    if (options.RepeatGiven) patch["repeat"] = options.Repeat;
                    if (!string.IsNullOrWhiteSpace(options.FireAt)) patch["fireAt"] = options.FireAt;
                    if (options.InMinutes > 0) patch["inMinutes"] = options.InMinutes;
                    if (options.EveryMinutes > 0) patch["everyMinutes"] = options.EveryMinutes;
                    if (!string.IsNullOrWhiteSpace(options.AtLocal)) patch["atLocal"] = options.AtLocal;
                    if (options.DaysOfWeek != 0) patch["daysOfWeek"] = options.DaysOfWeek;
                    if (!string.IsNullOrWhiteSpace(options.TimeZone)) patch["timeZoneId"] = options.TimeZone;
                    if (patch.Count == 1) return BoardCli.Refuse(host, "edit changes nothing: give at least one field.");
                    // CARD-2193: a changed Delegate task request needs a fresh acceptance; the server refuses it without one.
                    if (options.AcceptSpend) patch["acceptSpend"] = true;
                    if (!BoardCli.Send(http, options.Api, "PATCH", route, headers, OperatorApi.Json(patch), out answer, out failure)) return BoardCli.Refuse(host, failure);
                    host.Out.WriteLine(options.Json ? OperatorApi.Pretty(answer) : ScheduleLine(answer));
                    return 0;
                }
                case "enable":
                case "disable":
                {
                    if (!BoardCli.Send(http, options.Api, "GET", route, headers, null, out var current, out failure)) return BoardCli.Refuse(host, failure);
                    var patch = new JsonObject { ["concurrencyToken"] = BoardCli.Get(current, "concurrencyToken")?.DeepClone(), ["enabled"] = options.Verb == "enable" };
                    if (options.Verb == "enable" && options.AcceptSpend) patch["acceptSpend"] = true;
                    if (!BoardCli.Send(http, options.Api, "PATCH", route, headers, OperatorApi.Json(patch), out answer, out failure)) return BoardCli.Refuse(host, failure);
                    host.Out.WriteLine(options.Json ? OperatorApi.Pretty(answer) : ScheduleLine(answer));
                    return 0;
                }
                case "remove":
                    if (!BoardCli.Send(http, options.Api, "DELETE", route, headers, null, out _, out failure)) return BoardCli.Refuse(host, failure);
                    host.Out.WriteLine("removed " + options.Id);
                    return 0;
                default:
                    if (!BoardCli.Send(http, options.Api, "POST", route + "/fire-now", headers, null, out _, out failure)) return BoardCli.Refuse(host, failure);
                    host.Out.WriteLine("fired " + options.Id);
                    return 0;
            }
        }

        // --prompt, or the text of --prompt-file; null with the refusal when both are given or the file is missing.
        private static string ReadPrompt(ScheduleCliOptions options, IFileSystem files, out string refusal)
        {
            refusal = null;
            if (string.IsNullOrWhiteSpace(options.PromptFile)) return options.Prompt;
            if (!string.IsNullOrWhiteSpace(options.Prompt))
            {
                refusal = "Pass --prompt or --prompt-file, not both.";
                return null;
            }
            if (!files.File.Exists(options.PromptFile))
            {
                refusal = "PromptFile '" + options.PromptFile + "' was not found.";
                return null;
            }
            return files.File.ReadAllText(options.PromptFile, Encoding.UTF8);
        }

        // New-CreateBody: a Card schedule when --card is given, else a Prompt one for the agent; then the repeat's own field.
        // null with the refusal when a required value is missing or the prompt file cannot be read.
        private static JsonObject CreateBody(ScheduleCliOptions options, IFileSystem files, out string refusal)
        {
            refusal = null;
            var isCard = !string.IsNullOrWhiteSpace(options.Card);
            if ((isCard ? 1 : 0) + (options.Delegate ? 1 : 0) + (options.ReviewRun ? 1 : 0) > 1)
            {
                refusal = "Pass at most one of --card, --delegate and --review-run.";
                return null;
            }
            var body = new JsonObject
            {
                ["name"] = options.Name, ["kind"] = options.ReviewRun ? "ReviewRun" : options.Delegate ? "Delegate" : isCard ? "Card" : "Prompt",
                ["repeat"] = options.On.Length > 0 ? "Event" : options.Repeat,
            };
            if (!string.IsNullOrWhiteSpace(options.By)) body["createdBy"] = options.By;
            // GitHub #185: idle-aware delivery, the creator-end policy and the event trigger.
            if (options.WaitForIdle) body["waitForIdle"] = true;
            if (options.SkipIfActive) body["skipIfActive"] = true;
            if (options.HandOver) body["onCreatorEnd"] = "HandOver";
            if (options.On.Length > 0)
            {
                body["triggerEvent"] = options.On;
                if (!string.IsNullOrWhiteSpace(options.Subject)) body["triggerSubject"] = options.Subject.Trim();
                if (!string.IsNullOrWhiteSpace(options.Filter)) body["triggerFilter"] = options.Filter.Trim();
                if (options.Once) body["triggerOnce"] = true;
            }
            if (options.ReviewRun)
            {
                // GitHub #69: the review run each fire starts.
                var host = string.IsNullOrWhiteSpace(options.Host) ? (options.Pr > 0 ? "GitHub" : "Local") : options.Host;
                if (string.IsNullOrWhiteSpace(options.Repo) || (host == "GitHub" ? options.Pr <= 0 : string.IsNullOrWhiteSpace(options.Base)))
                {
                    refusal = "A review-run schedule requires --repo and --pr (GitHub) or --base (Local).";
                    return null;
                }
                var run = new JsonObject { ["host"] = host, ["repo"] = options.Repo };
                if (options.Pr > 0) run["prNumber"] = options.Pr;
                if (!string.IsNullOrWhiteSpace(options.Base)) run["baseSha"] = options.Base;
                if (!string.IsNullOrWhiteSpace(options.Head)) run["headSha"] = options.Head;
                if (!string.IsNullOrWhiteSpace(options.WorkflowRevision)) run["workflowRevisionId"] = options.WorkflowRevision;
                if (options.DryRun) run["dryRun"] = true;
                body["reviewRun"] = run;
                if (options.SkipIfPreviousOpen) body["skipIfPreviousOpen"] = true;
                if (options.AcceptSpend) body["acceptSpend"] = true;
            }
            else             if (options.Delegate)
            {
                // GitHub #98: the task each fire creates, as POST /api/agent-tasks takes it.
                var goal = ReadPrompt(options, files, out refusal);
                if (refusal != null) return null;
                if (string.IsNullOrWhiteSpace(goal) || string.IsNullOrWhiteSpace(options.Role))
                {
                    refusal = "A delegate schedule requires --role and the task prompt (--prompt or --prompt-file).";
                    return null;
                }
                if (string.IsNullOrWhiteSpace(options.Directory))
                {
                    // CARD-2192: a fire creates the task with no caller directory to inherit; without one it is refused every time.
                    refusal = "A delegate schedule requires --directory (the task's working directory): a fire has no caller directory to inherit.";
                    return null;
                }
                var task = new JsonObject { ["goal"] = goal, ["title"] = options.Name, ["role"] = options.Role };
                if (!string.IsNullOrWhiteSpace(options.Kind)) task["agentKind"] = options.Kind;
                if (!string.IsNullOrWhiteSpace(options.Model)) task["model"] = options.Model;
                if (options.Worktree) task["workspace"] = "Worktree";
                if (!string.IsNullOrWhiteSpace(options.Runner)) task["runnerId"] = options.Runner;
                if (!string.IsNullOrWhiteSpace(options.Scope)) task["scope"] = options.Scope;
                if (!string.IsNullOrWhiteSpace(options.BaseRef)) task["worktreeBaseRequestedRef"] = options.BaseRef;
                if (!string.IsNullOrWhiteSpace(options.Directory)) task["workingDirectory"] = options.Directory;
                body["delegate"] = task;
                if (options.SkipIfPreviousOpen) body["skipIfPreviousOpen"] = true;
                if (options.AcceptSpend) body["acceptSpend"] = true;
            }
            else if (isCard)
            {
                if (options.To.Length == 0)
                {
                    refusal = "A card schedule requires --to (Backlog, InProgress, or Review).";
                    return null;
                }
                body["cardId"] = options.Card;
                body["targetStatus"] = options.To;
                body["start"] = options.Start;
                if (options.AcceptSpend) body["acceptSpend"] = true;
            }
            else
            {
                var prompt = ReadPrompt(options, files, out refusal);
                if (refusal != null) return null;
                body["agent"] = string.IsNullOrWhiteSpace(options.Agent) ? null : options.Agent;
                if (!string.IsNullOrEmpty(prompt)) body["promptText"] = prompt;
            }
            if (!string.IsNullOrWhiteSpace(options.TimeZone)) body["timeZoneId"] = options.TimeZone;
            if (!string.IsNullOrWhiteSpace(options.WhenTargetDown)) body["whenTargetDown"] = options.WhenTargetDown;
            if (options.On.Length > 0) return body;
            if (options.InMinutes > 0)
            {
                body["inMinutes"] = options.InMinutes;
                return body;
            }
            switch (options.Repeat)
            {
                case "Once":
                    if (string.IsNullOrWhiteSpace(options.FireAt))
                    {
                        refusal = "Once requires --fire-at (UTC, e.g. 2026-09-04T09:00:00Z) or --in (e.g. 30m).";
                        return null;
                    }
                    body["fireAt"] = options.FireAt;
                    break;
                case "Interval":
                    if (options.EveryMinutes < 1)
                    {
                        refusal = "Interval requires --every-minutes (1..10080).";
                        return null;
                    }
                    body["everyMinutes"] = options.EveryMinutes;
                    break;
                default:
                    if (string.IsNullOrWhiteSpace(options.AtLocal))
                    {
                        refusal = "Daily requires --at-local (HH:mm).";
                        return null;
                    }
                    body["atLocal"] = options.AtLocal;
                    if (options.DaysOfWeek != 0) body["daysOfWeek"] = options.DaysOfWeek;
                    break;
            }
            return body;
        }

        /// <summary>Write-Preview: the next occurrences, the target, the effect, the spend, the start, the environment and the warnings.</summary>
        public static void WritePreview(NightlyHost host, JsonNode preview)
        {
            host.Out.WriteLine("Preview");
            foreach (var occurrence in BoardCli.Items(BoardCli.Get(preview, "nextOccurrences")))
                host.Out.WriteLine("  next  " + T(occurrence, "utc") + "  (" + T(occurrence, "local") + ")");
            var target = BoardCli.Get(preview, "target");
            if (BoardCli.Truthy(BoardCli.Get(target, "agentName")))
                host.Out.WriteLine("  agent " + T(target, "agentName") + "  live=" + T(target, "agentLive") + "  alwaysOn=" + T(target, "agentAlwaysOn") + "  session=" + T(target, "sessionStatus"));
            if (BoardCli.Truthy(BoardCli.Get(target, "cardIdentifier")))
                host.Out.WriteLine("  card  " + T(target, "cardIdentifier") + "  status=" + T(target, "cardStatus") + "  column=" + T(target, "cardColumn") + "  archived=" + T(target, "cardArchived"));
            host.Out.WriteLine("  effect " + T(preview, "effect"));
            host.Out.WriteLine("  spend  " + T(preview, "spend"));
            if (BoardCli.Get(preview, "willStartSession") != null)
                host.Out.WriteLine("  start  willStartSession=" + T(preview, "willStartSession") + "  willMove=" + T(preview, "willMove"));
            var environment = BoardCli.Get(preview, "environment");
            if (environment != null)
                host.Out.WriteLine("  env    orchestratorPaused=" + T(environment, "orchestratorPaused") + "  board=" + T(environment, "boardActiveCount") + "/" + T(environment, "boardCap")
                    + "  hold=" + T(environment, "modelAvailabilityHold") + "  assigned=" + T(environment, "assignedAgent") + "  definition=" + T(environment, "defaultDefinition"));
            foreach (var warning in BoardCli.Items(BoardCli.Get(preview, "warnings"))) host.Out.WriteLine("  warn   " + BoardCli.Text(warning));
        }

        /// <summary>Write-Schedule's line: "&lt;id&gt;  &lt;name&gt;  &lt;repeat&gt;  next &lt;local or utc&gt;  last &lt;outcome&gt;".</summary>
        public static string ScheduleLine(JsonNode row)
        {
            var next = BoardCli.Truthy(BoardCli.Get(row, "nextFireAtLocal")) ? T(row, "nextFireAtLocal") : T(row, "nextFireAt");
            return string.Format(CultureInfo.InvariantCulture, "{0}  {1}  {2}  next {3}  last {4}", T(row, "id"), T(row, "name"), T(row, "repeatDescription"), next, T(row, "lastOutcome"));
        }

        private static string T(JsonNode node, params string[] path) => BoardCli.Text(BoardCli.Get(node, path));
    }
}
