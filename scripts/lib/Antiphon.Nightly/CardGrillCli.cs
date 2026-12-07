// `antiphon-scripts card grill <verb> <card> [...]` (scripts/antiphon card grill ...): GitHub #182, grilling questionnaires on a
// card (grill-with-ui hosted by Antiphon; docs/features/016-card-grill/design.md). Verbs:
//   start  <card> --topic T [--intent I] [--people a,b] [--decider D] [--owner O] [--patch-file round1.json]
//          start a grill; prints its id and the page link to share (and whether the card's agent was told).
//   status <card> [--session ID]
//          without --session: the card's grills; with it: each question, each person's answer, disputes and decisions.
//   patch  <card> --session ID --file patch.json
//          the agent's patch (upstream's merge and validation rules); prints the server's one line.
// The card is named as for every card verb (CARD-0051, its alias or guid), resolved with the working directory as cwd.
// ANTIPHON_API (default http://localhost:17202) and ANTIPHON_TASK_TOKEN come from the environment. Exit 0 done; 1 a refused
// value, a missing file or a failed request (the server's detail on stderr); usage errors are NightlyUsageException. ASCII only.
using System;
using System.Collections.Generic;
using System.IO.Abstractions;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

namespace Antiphon.Nightly
{
    /// <summary>The options of <c>card grill</c>.</summary>
    public sealed class CardGrillCliOptions
    {
        public const string Usage = "card grill <start|status|patch> <card> [--topic T] [--intent I] [--people a,b] [--decider D] [--owner O]"
            + " [--patch-file P] [--session ID] [--file P]";

        private static readonly string[] Verbs = { "start", "status", "patch" };

        private static readonly Dictionary<string, string[]> Allowed = new Dictionary<string, string[]>(StringComparer.Ordinal)
        {
            ["start"] = new[] { "--topic", "--intent", "--people", "--decider", "--owner", "--patch-file" },
            ["status"] = new[] { "--session" },
            ["patch"] = new[] { "--session", "--file" },
        };

        public string Verb { get; init; } = "";

        public string Card { get; init; } = "";

        public IReadOnlyDictionary<string, string> Flags { get; init; } = new Dictionary<string, string>();

        public string Api { get; init; } = "";

        public string TaskToken { get; init; } = "";

        public string WorkingDirectory { get; init; } = "";

        public string Flag(string name) => Flags.TryGetValue(name, out var value) ? value : null;

        /// <summary>The arguments after <c>card grill</c>.</summary>
        public static CardGrillCliOptions Parse(string[] args, string api, string taskToken, string workingDirectory)
        {
            if (args == null || args.Length == 0 || !Verbs.Contains(args[0]))
                throw new NightlyUsageException("which grill verb? " + Usage);
            var verb = args[0];
            if (args.Length < 2 || args[1].StartsWith("--", StringComparison.Ordinal))
                throw new NightlyUsageException("which card? Pass it after the verb: scripts/antiphon card grill " + verb + " CARD-0051 ...");
            var flags = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 2; i < args.Length; i++)
            {
                var name = args[i];
                if (!name.StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
                    throw new NightlyUsageException("expected --flag value pairs after the card: " + Usage);
                if (!Allowed[verb].Contains(name))
                    throw new NightlyUsageException(name + " does not apply to grill " + verb + " (it takes " + string.Join(", ", Allowed[verb]) + ").");
                flags[name] = args[++i];
            }

            if (verb == "start" && string.IsNullOrWhiteSpace(flags.GetValueOrDefault("--topic")))
                throw new NightlyUsageException("grill start needs --topic.");
            if (verb == "patch" && (string.IsNullOrWhiteSpace(flags.GetValueOrDefault("--session")) || string.IsNullOrWhiteSpace(flags.GetValueOrDefault("--file"))))
                throw new NightlyUsageException("grill patch needs --session <id> and --file <patch.json>.");
            return new CardGrillCliOptions
            {
                Verb = verb, Card = args[1], Flags = flags, Api = OperatorApi.Base(api), TaskToken = taskToken ?? "", WorkingDirectory = workingDirectory ?? "",
            };
        }
    }

    /// <summary>Runs <c>card grill</c> against the API through <paramref name="http"/>.</summary>
    public static class CardGrillCli
    {
        public static int Run(CardGrillCliOptions options, NightlyHost host, IFileSystem files, NightlyReportHttp http)
        {
            if (options == null) throw new ArgumentNullException(nameof(options));
            if (host == null) throw new ArgumentNullException(nameof(host));
            var headers = BoardCli.Headers(options.TaskToken);
            var card = "/api/cards/" + Uri.EscapeDataString(options.Card.Trim());
            var scope = string.IsNullOrWhiteSpace(options.WorkingDirectory) ? "" : "?cwd=" + Uri.EscapeDataString(options.WorkingDirectory);

            JsonNode Request(string method, string path, string body)
            {
                if (!BoardCli.Send(http, options.Api, method, path, headers, body, out var answer, out var failure))
                    throw new GrillRefusal(failure);
                return answer;
            }

            try
            {
                switch (options.Verb)
                {
                    case "start":
                    {
                        var request = new JsonObject { ["topic"] = options.Flag("--topic") };
                        if (options.Flag("--intent") is string intent) request["intent"] = intent;
                        if (options.Flag("--decider") is string decider) request["decider"] = decider;
                        if (options.Flag("--owner") is string owner) request["owner"] = owner;
                        if (options.Flag("--people") is string people)
                            request["people"] = new JsonArray(people.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0).Select(p => (JsonNode)JsonValue.Create(p)).ToArray());
                        if (options.Flag("--patch-file") is string patchFile)
                            request["patch"] = JsonNode.Parse(Read(files, patchFile));
                        var started = Request("POST", card + "/grill" + scope, OperatorApi.Json(request));
                        var page = options.Api + BoardCli.Text(BoardCli.Get(started, "pageUrl"));
                        host.Out.WriteLine("grill " + BoardCli.Text(BoardCli.Get(started, "sessionId")) + " on " + BoardCli.Text(BoardCli.Get(started, "cardIdentifier"))
                            + ": " + page);
                        host.Out.WriteLine(BoardCli.Text(BoardCli.Get(started, "summary", "questions")) + " questions; "
                            + (BoardCli.Truthy(BoardCli.Get(started, "agentNotified")) ? "the card's agent was told" : "queued for the card's agent (none attached)"));
                        return 0;
                    }
                    case "patch":
                    {
                        var body = Read(files, options.Flag("--file"));
                        var answer = Request("POST", card + "/grill/" + Uri.EscapeDataString(options.Flag("--session")) + "/patch" + scope, body);
                        host.Out.WriteLine(OperatorApi.Json(answer));
                        return 0;
                    }
                    default:
                        return Status(options, host, card, scope, Request);
                }
            }
            catch (GrillRefusal refusal)
            {
                host.Error.WriteLine(refusal.Message);
                return 1;
            }
            catch (System.Text.Json.JsonException e)
            {
                host.Error.WriteLine("the patch file is not JSON: " + e.Message);
                return 1;
            }
        }

        private static int Status(CardGrillCliOptions options, NightlyHost host, string card, string scope, Func<string, string, string, JsonNode> request)
        {
            var session = options.Flag("--session");
            if (string.IsNullOrWhiteSpace(session))
            {
                var list = BoardCli.Items(request("GET", card + "/grill" + scope, null));
                if (list.Count == 0) host.Out.WriteLine("no grills on this card");
                foreach (var s in list) host.Out.WriteLine(SummaryLine(s, options.Api));
                return 0;
            }

            var status = request("GET", card + "/grill/" + Uri.EscapeDataString(session) + scope, null);
            host.Out.WriteLine(SummaryLine(BoardCli.Get(status, "session"), options.Api)
                + (BoardCli.Truthy(BoardCli.Get(status, "agentAttached")) ? "  agent attached" : "  no agent attached"));
            foreach (var q in BoardCli.Items(BoardCli.Get(status, "questions")))
            {
                var line = new StringBuilder();
                line.Append(BoardCli.Text(BoardCli.Get(q, "id"))).Append(" [").Append(BoardCli.Text(BoardCli.Get(q, "status"))).Append("] ")
                    .Append(BoardCli.Text(BoardCli.Get(q, "title")));
                var decision = BoardCli.Text(BoardCli.Get(q, "decisionLabel"));
                if (decision.Length > 0) line.Append(" -> ").Append(decision).Append(" (").Append(BoardCli.Text(BoardCli.Get(q, "settledBy"))).Append(')');
                if (BoardCli.Truthy(BoardCli.Get(q, "disputed"))) line.Append("  DISPUTED");
                if (BoardCli.Text(BoardCli.Get(q, "removed")).Length > 0) line.Append("  removed: ").Append(BoardCli.Text(BoardCli.Get(q, "removed")));
                host.Out.WriteLine(line.ToString());
                foreach (var a in BoardCli.Items(BoardCli.Get(q, "answers")))
                    host.Out.WriteLine("    " + BoardCli.Text(BoardCli.Get(a, "by")) + ": " + BoardCli.Text(BoardCli.Get(a, "label"))
                        + (BoardCli.Text(BoardCli.Get(a, "note")).Length > 0 ? " (" + BoardCli.Text(BoardCli.Get(a, "note")) + ")" : ""));
            }

            return 0;
        }

        private static string SummaryLine(JsonNode s, string api) =>
            "grill " + BoardCli.Text(BoardCli.Get(s, "id")) + " \"" + BoardCli.Text(BoardCli.Get(s, "topic")) + "\" owner=" + BoardCli.Text(BoardCli.Get(s, "owner"))
            + (BoardCli.Text(BoardCli.Get(s, "decider")).Length > 0 ? " decider=" + BoardCli.Text(BoardCli.Get(s, "decider")) : "")
            + " questions=" + BoardCli.Text(BoardCli.Get(s, "questions")) + " open=" + BoardCli.Text(BoardCli.Get(s, "open"))
            + " answered=" + BoardCli.Text(BoardCli.Get(s, "answered")) + " disputed=" + BoardCli.Text(BoardCli.Get(s, "disputed"))
            + " queued=" + BoardCli.Text(BoardCli.Get(s, "queued")) + " page=" + api + BoardCli.Text(BoardCli.Get(s, "pageUrl"));

        private static string Read(IFileSystem files, string path)
        {
            try
            {
                return files.File.ReadAllText(path, Encoding.UTF8);
            }
            catch (Exception e) when (e is System.IO.IOException || e is UnauthorizedAccessException || e is ArgumentException)
            {
                throw new GrillRefusal("cannot read " + path + ": " + e.Message);
            }
        }

        private sealed class GrillRefusal : Exception
        {
            public GrillRefusal(string message) : base(message) { }
        }
    }
}
