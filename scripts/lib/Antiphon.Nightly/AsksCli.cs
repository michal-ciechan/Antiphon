// `antiphon-scripts asks <verb> [...]` (scripts/antiphon asks ...): GitHub #183, the asks inbox (actionable updates out of
// Antiphon; docs/features/015-actionable-asks/design.md). Verbs:
//   list  [--state open|history|all|answered|expired|cancelled] [--limit N]
//         the asks you are asked, newest first: id, state, kind, title, and the actions you can take.
//   show  <ask-id>
//         one ask: its subject, body, actions, recipients and thread.
//   act   <ask-id> --text "/accept" [--version N]
//         a command as typed (/accept, /reject <reason>, /explain, /defer 2h, /help, an option such as /a), or free text for a
//         prompt; prints the reply and the ask's state.
//   reply <ask-id> --text T
//         an agent's answer to a prompt, posted into the ask's thread.
//   links [--all true]
//         your linked chat accounts (GitHub #183 phase 2): id, provider, account, delivery on or paused (--all adds revoked ones).
//   link-code
//         a one-time code to send as /link <code> from the Slack or Telegram account to link it (it needs a signed-in person or
//         the operator token, not a BYOA key).
//   unlink <link-id>
//         revokes a linked chat account.
//   smoke-test [--wait SECONDS]
//         GitHub #183 grill Q8: sends a test ask to your linked chat accounts through the configured gateway and reports each hop
//         (settings, link, gateway, open, outbound, the gateway's delivery receipt within --wait seconds, default 20); press the
//         test message's button to check the way back. Exit 1 when a hop failed.
// ANTIPHON_API (default http://localhost:17202) and ANTIPHON_TASK_TOKEN, ANTIPHON_API_KEY or ANTIPHON_TOKEN come from the
// environment (the key as X-Antiphon-Api-Key, never printed). Exit 0 done; 1 a refused action or a failed request (the server's
// detail on stderr: who can act, already answered by X at T); usage errors are NightlyUsageException. ASCII only.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>The options of <c>asks</c>.</summary>
    public sealed class AsksCliOptions
    {
        public const string Usage = "asks <list|show|act|reply|links|link-code|unlink|smoke-test> [<ask-id>|<link-id>] [--state S] [--limit N] [--text T] [--version N] [--all true] [--wait SECONDS]";

        private static readonly string[] Verbs = { "list", "show", "act", "reply", "links", "link-code", "unlink", "smoke-test" };

        private static readonly string[] WithoutId = { "list", "links", "link-code", "smoke-test" };

        private static readonly Dictionary<string, string[]> Allowed = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["list"] = new[] { "--state", "--limit" },
            ["show"] = new string[0],
            ["act"] = new[] { "--text", "--version" },
            ["reply"] = new[] { "--text" },
            ["links"] = new[] { "--all" },
            ["link-code"] = new string[0],
            ["unlink"] = new string[0],
            ["smoke-test"] = new[] { "--wait" },
        };

        public string Verb { get; init; } = "";

        public string Ask { get; init; } = "";

        public IReadOnlyDictionary<string, string> Flags { get; init; } = new Dictionary<string, string>();

        public string Api { get; init; } = "";

        public ReviewApiAuth Auth { get; init; } = new ReviewApiAuth();

        public string Flag(string name) => Flags.TryGetValue(name, out var value) ? value : null;

        /// <summary>The arguments after <c>asks</c>.</summary>
        public static AsksCliOptions Parse(string[] args, string api, ReviewApiAuth auth)
        {
            if (args == null || args.Length == 0 || !Verbs.Contains(args[0]))
                throw new NightlyUsageException("which asks verb? " + Usage);
            var verb = args[0];
            var next = 1;
            var ask = "";
            if (!WithoutId.Contains(verb))
            {
                var what = verb == "unlink" ? "link" : "ask";
                if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
                    throw new NightlyUsageException("which " + what + "? Pass its id after the verb: scripts/antiphon asks " + verb + " <" + what + "-id> ...");
                if (!Guid.TryParse(args[1], out var id))
                    throw new NightlyUsageException("'" + args[1] + "' is not " + (what == "link" ? "a link id (a guid, as asks links prints it)." : "an ask id (a guid, as asks list prints it)."));
                ask = id.ToString("D");
                next = 2;
            }

            var flags = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = next; i < args.Length; i++)
            {
                var name = args[i];
                if (!name.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                    throw new NightlyUsageException("expected --flag value pairs: " + Usage);
                if (!Allowed[verb].Contains(name))
                    throw new NightlyUsageException(name + " does not apply to asks " + verb
                        + (Allowed[verb].Length == 0 ? " (it takes no flags)." : " (it takes " + string.Join(", ", Allowed[verb]) + ")."));
                flags[name] = args[++i];
            }

            if ((verb == "act" || verb == "reply") && string.IsNullOrWhiteSpace(flags.TryGetValue("--text", out var text) ? text : null))
                throw new NightlyUsageException("asks " + verb + " needs --text (for example --text \"/accept\").");
            if (flags.TryGetValue("--version", out var version) && !int.TryParse(version, out _))
                throw new NightlyUsageException("--version is the ask's version number, as asks show prints it.");
            if (flags.TryGetValue("--wait", out var wait) && (!int.TryParse(wait, out var seconds) || seconds < 0 || seconds > 120))
                throw new NightlyUsageException("--wait is how many seconds to wait for the gateway's delivery receipt, 0 to 120.");
            if (flags.TryGetValue("--limit", out var limit) && !int.TryParse(limit, out _))
                throw new NightlyUsageException("--limit is a number.");
            return new AsksCliOptions { Verb = verb, Ask = ask, Flags = flags, Api = OperatorApi.Base(api), Auth = auth ?? new ReviewApiAuth() };
        }
    }

    /// <summary>Runs <c>asks</c> against the API through <paramref name="http"/>.</summary>
    public static class AsksCli
    {
        public static int Run(AsksCliOptions options, NightlyHost host, NightlyReportHttp http)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            var headers = options.Auth.Headers();
            var path = "/api/asks/" + options.Ask;
            JsonNode Request(string method, string route, string body)
            {
                if (!BoardCli.Send(http, options.Api, method, route, headers, body, out var answer, out var failure))
                    throw new AskRefusal(failure);
                return answer;
            }

            try
            {
                switch (options.Verb)
                {
                    case "list":
                    {
                        var query = "?state=" + Uri.EscapeDataString(options.Flag("--state") ?? "open")
                            + (options.Flag("--limit") is string limit ? "&limit=" + limit : "");
                        var asks = BoardCli.Items(Request("GET", "/api/asks" + query, null));
                        if (asks.Count == 0) host.Out.WriteLine("no asks");
                        foreach (var ask in asks)
                            host.Out.WriteLine(Line(ask));
                        return 0;
                    }
                    case "show":
                        Show(host, Request("GET", path, null), options.Api);
                        return 0;
                    case "act":
                    {
                        var request = new JsonObject { ["text"] = options.Flag("--text"), ["channel"] = "cli" };
                        if (options.Flag("--version") is string version) request["version"] = int.Parse(version);
                        var result = Request("POST", path + "/act", OperatorApi.Json(request));
                        host.Out.WriteLine(BoardCli.Text(BoardCli.Get(result, "reply")));
                        host.Out.WriteLine(Line(BoardCli.Get(result, "ask")));
                        return 0;
                    }
                    case "links":
                    {
                        var all = string.Equals(options.Flag("--all"), "true", StringComparison.OrdinalIgnoreCase);
                        var links = BoardCli.Items(Request("GET", "/api/asks/links" + (all ? "?all=true" : ""), null));
                        if (links.Count == 0) host.Out.WriteLine("no linked chat accounts; link one with: scripts/antiphon asks link-code");
                        foreach (var link in links)
                        {
                            var revoked = BoardCli.Text(BoardCli.Get(link, "revokedAt"));
                            host.Out.WriteLine(BoardCli.Text(BoardCli.Get(link, "id")) + " " + BoardCli.Text(BoardCli.Get(link, "provider")) + " "
                                + (BoardCli.Text(BoardCli.Get(link, "displayName")) is { Length: > 0 } name ? name : BoardCli.Text(BoardCli.Get(link, "providerUserId")))
                                + (revoked.Length > 0 ? " [revoked " + revoked + "]" : BoardCli.Truthy(BoardCli.Get(link, "enabled")) ? " [delivery on]" : " [delivery paused]"));
                        }

                        return 0;
                    }
                    case "link-code":
                    {
                        var code = Request("POST", "/api/asks/links/code", "{}");
                        host.Out.WriteLine(BoardCli.Text(BoardCli.Get(code, "code")));
                        host.Out.WriteLine(BoardCli.Text(BoardCli.Get(code, "instructions")));
                        return 0;
                    }
                    case "smoke-test":
                    {
                        var body = new JsonObject();
                        if (options.Flag("--wait") is string wait) body["waitSeconds"] = int.Parse(wait);
                        var result = Request("POST", "/api/asks/smoke-test", OperatorApi.Json(body));
                        foreach (var hop in BoardCli.Items(BoardCli.Get(result, "hops")))
                            host.Out.WriteLine((BoardCli.Truthy(BoardCli.Get(hop, "ok")) ? "[ok]   " : "[FAIL] ") + BoardCli.Text(BoardCli.Get(hop, "name")) + ": "
                                + BoardCli.Text(BoardCli.Get(hop, "detail")));
                        var passed = BoardCli.Truthy(BoardCli.Get(result, "ok"));
                        host.Out.WriteLine(passed ? "smoke test passed" : "smoke test failed");
                        return passed ? 0 : 1;
                    }
                    case "unlink":
                        Request("DELETE", "/api/asks/links/" + options.Ask, null);
                        host.Out.WriteLine("unlinked " + options.Ask);
                        return 0;
                    default:
                    {
                        var answer = Request("POST", path + "/reply", OperatorApi.Json(new JsonObject { ["text"] = options.Flag("--text") }));
                        host.Out.WriteLine("replied; " + Line(answer));
                        return 0;
                    }
                }
            }
            catch (AskRefusal refusal)
            {
                host.Error.WriteLine(refusal.Message);
                return 1;
            }
        }

        /// <summary>One ask on one line: id, state, kind, title and, while you can act, its commands.</summary>
        public static string Line(JsonNode ask)
        {
            var line = BoardCli.Text(BoardCli.Get(ask, "id")) + " [" + BoardCli.Text(BoardCli.Get(ask, "state")) + "] "
                + BoardCli.Text(BoardCli.Get(ask, "kind")) + ": " + BoardCli.Text(BoardCli.Get(ask, "title"));
            var answeredBy = BoardCli.Text(BoardCli.Get(ask, "answeredBy"));
            if (answeredBy.Length > 0)
                line += " (answered by " + answeredBy + ": " + BoardCli.Text(BoardCli.Get(ask, "answerActionId")) + ")";
            if (BoardCli.Truthy(BoardCli.Get(ask, "canAct")))
                line += "  " + string.Join(" ", BoardCli.Items(BoardCli.Get(ask, "actions")).Select(a => BoardCli.Text(BoardCli.Get(a, "command")).Split(' ')[0]));
            return line;
        }

        private static void Show(NightlyHost host, JsonNode ask, string api)
        {
            host.Out.WriteLine(Line(ask) + "  v" + BoardCli.Text(BoardCli.Get(ask, "version")));
            var link = BoardCli.Text(BoardCli.Get(ask, "subject", "link"));
            if (link.Length > 0) host.Out.WriteLine("subject: " + BoardCli.Text(BoardCli.Get(ask, "subject", "kind")) + " " + (link.StartsWith("/", StringComparison.Ordinal) ? api + link : link));
            host.Out.WriteLine(BoardCli.Text(BoardCli.Get(ask, "body")));
            host.Out.WriteLine("asked: " + string.Join(", ", BoardCli.Items(BoardCli.Get(ask, "recipients"))
                .Select(r => BoardCli.Text(BoardCli.Get(r, "login")) + " (" + BoardCli.Text(BoardCli.Get(r, "reason")) + ")")));
            foreach (var action in BoardCli.Items(BoardCli.Get(ask, "actions")))
                host.Out.WriteLine("  " + BoardCli.Text(BoardCli.Get(action, "command")) + "  " + BoardCli.Text(BoardCli.Get(action, "label")));
            foreach (var entry in BoardCli.Items(BoardCli.Get(ask, "thread")))
                host.Out.WriteLine("#" + BoardCli.Text(BoardCli.Get(entry, "seq")) + " " + BoardCli.Text(BoardCli.Get(entry, "at")) + " "
                    + BoardCli.Text(BoardCli.Get(entry, "author")) + " " + BoardCli.Text(BoardCli.Get(entry, "kind")) + ": " + BoardCli.Text(BoardCli.Get(entry, "text"))
                    + (BoardCli.Truthy(BoardCli.Get(entry, "pending")) ? "  (waiting for the agent)" : ""));
        }

        private sealed class AskRefusal : Exception
        {
            public AskRefusal(string message) : base(message) { }
        }
    }
}
