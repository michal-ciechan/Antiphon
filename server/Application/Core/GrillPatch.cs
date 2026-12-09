using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Antiphon.Server.Application.Core;

/// <summary>
/// GitHub #182: a patch the grill-with-ui rules refuse. The message is upstream's own text (server.mjs <c>PatchError</c>), so an
/// agent that learnt the rules from SKILL.md reads the same refusal through Antiphon's API.
/// </summary>
public sealed class GrillPatchException(string message) : Exception(message);

/// <summary>The one short line upstream's <c>patch</c> prints, never the state itself.</summary>
public sealed record GrillPatchSummary(bool Ok, int Questions, int Open, int Handled, int Bytes);

/// <summary>
/// GitHub #182: grill-with-ui's <c>patch</c> (server.mjs <c>applyPatch</c>, <c>stampTimes</c>, <c>validateState</c> and
/// <c>validateAxesChange</c> at the pinned commit) ported rule for rule, so the session state on a card is written exactly as the
/// local skill writes state.json:
/// <list type="bullet">
/// <item><c>null</c> deletes a key, at any level.</item>
/// <item><c>agent</c> and <c>visual</c> merge one level (<c>visual.thread</c> and <c>visual.queued</c> append).</item>
/// <item><c>questions</c> are keyed by id: a known id merges one level (its thread appends); an unknown id with a title is a new
/// question, appended with defaults; without a title it is an error.</item>
/// <item><c>terms</c> are keyed by term: a known term is replaced whole, a new one appended.</item>
/// <item>Any other key is replaced whole, so a field a newer upstream adds is carried through untouched.</item>
/// </list>
/// The server stamps the times the agent leaves out. The port is pinned to server.mjs by its hash in
/// <c>server/ThirdParty/grill-with-ui/pin.json</c> (GrillUpstreamPinTests): a pin bump that changes server.mjs fails that test until
/// this port is reviewed against the new rules. Antiphon's own additive fields are checked separately (<see cref="ValidateAdditive"/>).
/// </summary>
public static class GrillPatch
{
    public static readonly IReadOnlyList<string> Statuses = ["open", "answered", "deferred", "reopened"];
    public static readonly IReadOnlyList<string> AnswerKinds = ["accept", "option", "text"];
    public static readonly IReadOnlyList<string> Levels = ["skim", "check", "careful", "yours"];
    public static readonly IReadOnlyList<string> Ratings = ["good", "mixed", "poor", "na"];

    public static readonly IReadOnlyList<(string Key, string Name)> DefaultAxes =
        [("ux", "User experience"), ("correct", "Technical correctness"), ("risk", "Risk"), ("cost", "Cost")];

    private static readonly string[] ThreadAppends = ["thread"];
    private static readonly string[] VisualAppends = ["thread", "queued"];

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly JsonSerializerOptions Compact = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The ISO time upstream stamps (<c>new Date().toISOString()</c>).</summary>
    public static string Now(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>
    /// Parses a patch body as upstream's <c>cmdPatch</c> does: empty text and text that is not JSON are refused with its lines.
    /// </summary>
    public static JsonNode? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new GrillPatchException("empty patch: send a JSON object shaped like state.json");
        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException e)
        {
            throw new GrillPatchException($"the patch is not valid JSON (state unchanged): {OneLine(e.Message)}");
        }
    }

    /// <summary>
    /// Merges <paramref name="patch"/> into a copy of <paramref name="state"/>, validates the result and the axes rule, and returns it.
    /// <paramref name="state"/> is never changed; a refusal throws <see cref="GrillPatchException"/>.
    /// </summary>
    public static JsonObject Patch(JsonObject state, JsonNode? patch, string now)
    {
        var next = Apply(state, patch, now);
        Validate(next);
        ValidateAxesChange(state, next);
        ValidateAdditive(next);
        return next;
    }

    /// <summary>The summary line of a patched state (<c>{"ok":true,"questions":12,"open":3,"handled":14,"bytes":41233}</c>).</summary>
    public static GrillPatchSummary Summarize(JsonObject state)
    {
        var questions = state["questions"] as JsonArray ?? [];
        var open = questions.Count(q => q is JsonObject o && IsOpen(o));
        return new GrillPatchSummary(true, questions.Count, open, Handled(state), Encoding.UTF8.GetByteCount(Serialize(state)));
    }

    /// <summary><c>agent.handled</c>, or 0 (upstream's <c>Number(next.agent &amp;&amp; next.agent.handled) || 0</c>).</summary>
    public static int Handled(JsonObject state) =>
        state["agent"] is JsonObject agent && agent["handled"] is JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? (int)d : 0;

    public static bool IsOpen(JsonObject q) => Str(q["status"]) is "open" or "reopened";

    /// <summary>The state as upstream writes state.json: two-space indented JSON and a trailing newline.</summary>
    public static string Serialize(JsonObject state) => state.ToJsonString(Indented) + "\n";

    public static string SerializeCompact(JsonNode? node) => node is null ? "null" : node.ToJsonString(Compact);

    // ---- applyPatch ----

    public static JsonObject Apply(JsonObject state, JsonNode? patch, string now)
    {
        if (patch is not JsonObject p)
            throw Bad("the patch must be a JSON object shaped like state.json");
        var output = (JsonObject)state.DeepClone();
        foreach (var (k, v) in FieldsOf(StampTimes(p, state, now), "the patch"))
        {
            if (v is null)
                output.Remove(k);
            else if (k == "agent")
                Set(output, "agent", MergeOne(Get(output, "agent"), v, "agent"));
            else if (k == "visual")
                Set(output, "visual", MergeOne(Get(output, "visual"), v, "visual", VisualAppends));
            else if (k == "questions")
                Set(output, "questions", PatchQuestions(Get(output, "questions"), v));
            else if (k == "terms")
                Set(output, "terms", PatchTerms(Get(output, "terms"), v));
            else
                Set(output, k, Clean(v));
        }

        return output;
    }

    // Agents do not reliably know the current time, so the server stamps every time the patch leaves out (or gives as null); an
    // explicit time always wins.
    private static JsonObject StampTimes(JsonObject p, JsonObject state, string now)
    {
        var output = (JsonObject)p.DeepClone();
        if (output["agent"] is JsonObject agent && agent["status"] is not null)
            Fill(agent, "since", now);
        if (output["finished"] is JsonObject finished)
            Fill(finished, "at", now);
        if (output["questions"] is JsonArray questions)
        {
            foreach (var q in questions.OfType<JsonObject>())
            {
                if (q["explore"] is JsonObject explore)
                    Fill(explore, "at", now);
                if (q.ContainsKey("thread"))
                    Messages(q["thread"], now);
            }
        }

        if (output["visual"] is JsonObject visual)
        {
            var hasCurrent = state["visual"] is JsonObject current && current.ContainsKey("version");
            var currentVersion = hasCurrent ? state["visual"]!["version"] : null;
            if (visual["version"] is { } version && (!hasCurrent || !StrictEquals(version, currentVersion)))
                Fill(visual, "at", now);
            if (visual["drawing"] is JsonObject drawing)
                Fill(drawing, "since", now);
            if (visual.ContainsKey("thread"))
                Messages(visual["thread"], now);
        }

        return output;
    }

    private static void Fill(JsonObject o, string key, string now)
    {
        if (o[key] is null)
            o[key] = now;
    }

    private static void Messages(JsonNode? list, string now)
    {
        if (list is not JsonArray array)
            return;
        foreach (var m in array.OfType<JsonObject>())
            Fill(m, "at", now);
    }

    // JS strict equality of two JSON values: numbers by value, strings ordinal, booleans; objects and arrays never (by reference).
    private static bool StrictEquals(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null)
            return a is null && b is null;
        if (a is not JsonValue x || b is not JsonValue y)
            return false;
        var kind = x.GetValueKind();
        if (kind != y.GetValueKind())
            return false;
        return kind switch
        {
            JsonValueKind.Number => x.GetValue<double>() == y.GetValue<double>(),
            JsonValueKind.String => x.GetValue<string>() == y.GetValue<string>(),
            _ => true,
        };
    }

    private static JsonArray AppendTo(PatchTarget current, JsonNode? added, string where)
    {
        if (added is not JsonArray list)
            throw Bad($"{where} in a patch must be an array of the new entries to append");
        if (current.Exists && current.Value is not JsonArray)
            throw Bad($"{where} in state.json is not an array");
        var output = new JsonArray();
        if (current.Value is JsonArray existing)
            foreach (var item in existing)
                output.Add(item?.DeepClone());
        foreach (var item in list)
            output.Add(Clean(item));
        return output;
    }

    // One level: each key given replaces that key (null deletes it); keys in appends append.
    private static JsonObject MergeOne(PatchTarget current, JsonNode p, string where, IReadOnlyList<string>? appends = null)
    {
        if (p is not JsonObject patch)
            throw Bad($"{where} in a patch must be an object");
        var output = current.Value is JsonObject existing ? (JsonObject)existing.DeepClone() : new JsonObject();
        foreach (var (k, v) in FieldsOf(patch, where))
        {
            if (v is null)
                output.Remove(k);
            else if (appends is not null && appends.Contains(k))
                Set(output, k, AppendTo(Get(output, k), v, $"{where}.{k}"));
            else
                Set(output, k, Clean(v));
        }

        return output;
    }

    private static JsonArray PatchQuestions(PatchTarget current, JsonNode list)
    {
        if (list is not JsonArray entries)
            throw Bad("questions in a patch must be an array of entries, each with an id");
        if (current.Value is not JsonArray existing)
            throw Bad("questions in state.json is not an array");
        var qs = existing.Select(q => q?.DeepClone()).ToList();
        foreach (var entry in entries)
        {
            if (entry is not JsonObject p || Str(p["id"]) is not { Length: > 0 } id)
                throw Bad("every question entry in a patch needs a string id");
            var i = qs.FindIndex(q => q is JsonObject o && Str(o["id"]) == id);
            if (i >= 0)
            {
                qs[i] = MergeOne(new PatchTarget(true, qs[i]), p, id, ThreadAppends);
                continue;
            }

            if (p["title"] is null)
            {
                var ids = string.Join(", ", qs.Select(q => q is JsonObject o ? JsText(o["id"]) : ""));
                throw Bad($"no question {JsString(id)} in state.json (ids: {(ids.Length == 0 ? "none yet" : ids)}); a new question needs round, title, and rec");
            }

            var missing = new[] { "round", "rec" }.Where(k => p[k] is null).ToList();
            if (missing.Count > 0)
                throw Bad($"new question {id} needs {string.Join(" and ", missing)}");
            var created = MergeOne(new PatchTarget(false, null), p, id, ThreadAppends);
            foreach (var (k, d) in NewQuestionDefaults())
                if (!created.ContainsKey(k))
                    created[k] = d;
            qs.Add(created);
        }

        return new JsonArray(qs.ToArray());
    }

    private static IEnumerable<(string, JsonNode)> NewQuestionDefaults() =>
    [
        ("status", JsonValue.Create("open")), ("deps", new JsonArray()), ("options", new JsonArray()), ("thread", new JsonArray()),
        ("durable", JsonValue.Create(false)), ("updated", JsonValue.Create(false)),
    ];

    private static JsonArray PatchTerms(PatchTarget current, JsonNode list)
    {
        if (list is not JsonArray entries)
            throw Bad("terms in a patch must be an array of entries, each with a term");
        if (current.Value is not null && current.Value is not JsonArray)
            throw Bad("terms in state.json is not an array");
        var ts = (current.Value as JsonArray ?? []).Select(t => t?.DeepClone()).ToList();
        foreach (var entry in entries)
        {
            if (entry is not JsonObject t || Str(t["term"]) is not { Length: > 0 } term)
                throw Bad("every term entry in a patch needs a string term");
            var i = ts.FindIndex(x => x is JsonObject o && Str(o["term"]) == term);
            if (i >= 0)
                ts[i] = Clean(t);
            else
                ts.Add(Clean(t));
        }

        return new JsonArray(ts.ToArray());
    }

    // A value written whole carries no null-valued keys: null means "delete" everywhere.
    private static JsonNode? Clean(JsonNode? v) => v switch
    {
        JsonArray a => new JsonArray(a.Select(Clean).ToArray()),
        JsonObject o => new JsonObject(o.Where(e => e.Value is not null).Select(e => KeyValuePair.Create(e.Key, Clean(e.Value)))),
        null => null,
        _ => v.DeepClone(),
    };

    private static List<(string Key, JsonNode? Value)> FieldsOf(JsonObject p, string where)
    {
        if (p.ContainsKey("__proto__"))
            throw Bad($"\"__proto__\" in {where} is not a state.json field");
        return p.Select(e => (e.Key, e.Value)).ToList();
    }

    // ---- validateState ----

    /// <summary>
    /// The shape the page and SKILL.md rely on: every field the page reads must have the type the render uses it as. Throws
    /// <see cref="GrillPatchException"/> with upstream's message for the first problem.
    /// </summary>
    public static void Validate(JsonObject s)
    {
        foreach (var k in new[] { "topic", "intent", "doc", "project", "created", "note" })
            Check(s, k, IsStr, $"{k} must be a string");
        if (s.ContainsKey("finished"))
        {
            Need(s["finished"] is JsonObject, "finished must be an object ({\"doc\",\"visual\",\"at\"})");
            Texts((JsonObject)s["finished"]!, ["doc", "visual", "at"], "finished");
        }

        if (s.ContainsKey("agent"))
        {
            Need(s["agent"] is JsonObject, "agent must be an object");
            var agent = (JsonObject)s["agent"]!;
            Check(agent, "status", v => Str(v) is "waiting" or "working", "agent.status must be \"waiting\" or \"working\"");
            Check(agent, "since", IsStr, "agent.since must be an ISO time string");
            Check(agent, "handled", IsCount, "agent.handled must be a whole number (the seq of the last handled send)");
        }

        if (s.ContainsKey("terms"))
        {
            Need(s["terms"] is JsonArray, "terms must be an array");
            var i = 0;
            foreach (var t in (JsonArray)s["terms"]!)
            {
                Need(t is JsonObject o && IsStr(o["term"]), $"terms[{i}] needs a string term");
                var term = (JsonObject)t!;
                var w = $"term {JsString(Str(term["term"])!)}";
                Check(term, "def", IsStr, $"{w}: def must be a string");
                Check(term, "avoid", IsStrs, $"{w}: avoid must be an array of strings");
                i++;
            }
        }

        var axisKeys = DefaultAxes.Select(a => a.Key).ToList();
        if (s.ContainsKey("axes"))
        {
            Need(s["axes"] is JsonArray { Count: > 0 }, "axes must be a non-empty array of {\"key\",\"name\"}; leave it out (patch null) for the default four");
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var i = 0;
            foreach (var a in (JsonArray)s["axes"]!)
            {
                Need(a is JsonObject o && Str(o["key"]) is { } key && key.Trim() != "" && Str(o["name"]) is { } name && name.Trim() != "",
                    $"axes[{i}] must be {{\"key\",\"name\"}} with a non-empty string key and name");
                var axisKey = Str(a!["key"])!;
                Need(seen.Add(axisKey), $"axis key {axisKey} appears twice in axes");
                i++;
            }

            axisKeys = ((JsonArray)s["axes"]!).Select(a => Str(a!["key"])!).ToList();
        }

        Need(s["questions"] is JsonArray, "questions must be an array");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var node in (JsonArray)s["questions"]!)
        {
            Need(node is JsonObject questionNode && Str(questionNode["id"]) is { Length: > 0 }, $"questions[{index}] needs a string id");
            var q = (JsonObject)node!;
            var w = Str(q["id"])!;
            Need(ids.Add(w), $"question id {w} appears twice");
            Need(q["round"] is JsonValue round && round.GetValueKind() == JsonValueKind.Number && double.IsFinite(round.GetValue<double>()), $"{w}.round must be a number");
            Need(IsStr(q["title"]), $"{w}.title must be a string");
            Need(Str(q["status"]) is { } status && Statuses.Contains(status), $"{w}.status must be one of {string.Join("|", Statuses)}");
            Need(q["rec"] is JsonObject, $"{w}.rec must be an object ({{\"option\",\"why\"}}, {{\"options\",\"why\"}} or {{\"text\",\"why\"}})");
            var rec = (JsonObject)q["rec"]!;
            Texts(rec, ["option", "text", "why"], $"{w}.rec");
            Check(rec, "options", IsStrs, $"{w}.rec.options must be an array of option letters");
            Check(q, "multi", IsBool, $"{w}.multi must be true or false");
            Check(q, "body", IsStr, $"{w}.body must be a string");
            Check(q, "deps", IsStrs, $"{w}.deps must be an array of question ids");
            Check(q, "options", v => v is JsonArray optionList
                    && optionList.All(x => x is JsonObject opt && IsStr(opt["k"]) && (!opt.ContainsKey("text") || IsStr(opt["text"]))),
                $"{w}.options must be an array of {{\"k\",\"text\"}} with string k and text");
            Check(q, "level", v => Str(v) is { } level && Levels.Contains(level), $"{w}.level must be one of {string.Join("|", Levels)}");
            Check(q, "levelReason", IsStr, $"{w}.levelReason must be a string");
            if (q.ContainsKey("level"))
                Need(Str(q["levelReason"]) is { } reason && reason.Trim() != "",
                    $"{w}.levelReason is required with a level: a short line saying what drove it (\"high stakes, close call\")");
            var optionIndex = 0;
            foreach (var option in q["options"] as JsonArray ?? [])
            {
                var optionObject = option as JsonObject;
                if (optionObject is null || !optionObject.ContainsKey("ratings"))
                {
                    optionIndex++;
                    continue;
                }

                var where = $"{w}.options[{optionIndex}].ratings";
                Need(Str(q["level"]) != "yours", $"{w} is a Your-call question (level \"yours\"), so its options carry no ratings: drop {where}");
                Need(optionObject["ratings"] is JsonObject, $"{where} must be an object from axis key to {string.Join("|", Ratings)}");
                foreach (var (k, v) in (JsonObject)optionObject["ratings"]!)
                {
                    Need(axisKeys.Contains(k), $"{where}: {k} is not an axis of this grill (axes: {string.Join(", ", axisKeys)})");
                    Need(Str(v) is { } rating && Ratings.Contains(rating), $"{where}.{k} must be one of {string.Join("|", Ratings)}");
                }

                optionIndex++;
            }

            if (q.ContainsKey("answer"))
            {
                Need(q["answer"] is JsonObject answerNode && Str(answerNode["kind"]) is { } kind && AnswerKinds.Contains(kind),
                    $"{w}.answer.kind must be one of {string.Join("|", AnswerKinds)}");
                var answer = (JsonObject)q["answer"]!;
                Texts(answer, ["option", "text"], $"{w}.answer");
                Check(answer, "options", IsStrs, $"{w}.answer.options must be an array of option letters");
            }

            if (q.ContainsKey("explore"))
            {
                Need(q["explore"] is JsonObject e && e["rows"] is JsonArray, $"{w}.explore must be {{\"at\",\"rows\":[…]}}");
                var explore = (JsonObject)q["explore"]!;
                Check(explore, "at", IsStr, $"{w}.explore.at must be an ISO time string");
                var rowIndex = 0;
                foreach (var row in (JsonArray)explore["rows"]!)
                {
                    var where = $"{w}.explore.rows[{rowIndex}]";
                    Need(row is JsonObject, $"{where} must be {{\"option\",\"pros\":[…],\"cons\":[…]}}");
                    Check((JsonObject)row!, "option", IsStr, $"{where}.option must be a string");
                    foreach (var k in new[] { "pros", "cons" })
                        Check((JsonObject)row!, k, IsStrs, $"{where}.{k} must be an array of strings");
                    rowIndex++;
                }
            }

            foreach (var k in new[] { "durable", "updated" })
                Check(q, k, IsBool, $"{w}.{k} must be true or false");
            if (q.ContainsKey("thread"))
                ValidateMessages(q["thread"], $"{w}.thread");
            index++;
        }

        if (s.ContainsKey("visual"))
        {
            Need(s["visual"] is JsonObject, "visual must be an object");
            var v = (JsonObject)s["visual"]!;
            Check(v, "kind", x => Str(x) is "prototype" or "diagram", "visual.kind must be \"prototype\" or \"diagram\"");
            Check(v, "version", IsCount, "visual.version must be a whole number");
            Need(v.ContainsKey("kind") && v.ContainsKey("version"), "visual needs kind and version; the first Visualize draw creates it (version 0)");
            Check(v, "stale", IsBool, "visual.stale must be true or false");
            Texts(v, ["note", "at"], "visual");
            Check(v, "drawing", x => x is JsonObject d && (!d.ContainsKey("since") || IsStr(d["since"])), "visual.drawing must be {\"since\":\"ISO\",\"seq\":N}");
            Check(v, "queued", IsStrs, "visual.queued must be an array of strings");
            if (v.ContainsKey("thread"))
                ValidateMessages(v["thread"], "visual.thread");
        }
    }

    private static void ValidateMessages(JsonNode? list, string where)
    {
        Need(list is JsonArray, $"{where} must be an array");
        var i = 0;
        foreach (var m in (JsonArray)list!)
        {
            Need(m is JsonObject o && Str(o["who"]) is "user" or "agent" && IsStr(o["text"]) && (!o.ContainsKey("at") || IsStr(o["at"])),
                $"{where}[{i}] must be {{\"who\":\"user\"|\"agent\",\"text\":\"…\",\"at\":\"ISO\"}}");
            i++;
        }
    }

    /// <summary>Axis keys, names and order cannot change while ratings remain, before and after the patch.</summary>
    public static void ValidateAxesChange(JsonObject previous, JsonObject next)
    {
        if (!HasRatings(previous) || !HasRatings(next))
            return;
        if (AxesText(previous) != AxesText(next))
            throw Bad("axes cannot change while ratings remain; choose axes before rating options");
    }

    private static bool HasRatings(JsonObject s) =>
        s["questions"] is JsonArray qs && qs.Any(q => q is JsonObject o && o["options"] is JsonArray options
            && options.Any(x => x is JsonObject option && option["ratings"] is JsonObject ratings && ratings.Count > 0));

    private static string AxesText(JsonObject s)
    {
        if (s["axes"] is null)
            return string.Join(";", DefaultAxes.Select(a => SerializeCompact(new JsonArray(a.Key, a.Name))));
        return s["axes"] is JsonArray axes
            ? string.Join(";", axes.Select(a => SerializeCompact(new JsonArray(a?["key"]?.DeepClone(), a?["name"]?.DeepClone()))))
            : SerializeCompact(s["axes"]);
    }

    // ---- Antiphon's additive fields (never loosen upstream's rules) ----

    /// <summary>
    /// GitHub #182: Antiphon's additive question fields, checked after upstream's rules so a bad one is refused with the same
    /// contract: <c>showIf</c>/<c>skipIf</c> (a condition <c>{"q","in":[letters]}</c>, <c>{"q","notIn":[…]}</c> or
    /// <c>{"q","answered":true|false}</c>, or a list of them), <c>removed</c> (why a question no longer applies), <c>kind</c>
    /// (<c>ranking</c>, <c>review</c> and the other question kinds), <c>review</c> (a proposal under review), <c>preview</c> (<c>{"page"}</c> or <c>{"code","lang"}</c>) and the top-level
    /// <c>checkpoints</c> (settled-question counts at which the agent proposes card changes).
    /// </summary>
    public static void ValidateAdditive(JsonObject s)
    {
        if (s.ContainsKey("checkpoints"))
            Need(s["checkpoints"] is JsonArray c && c.All(x => IsCount(x) && x!.GetValue<double>() > 0),
                "checkpoints must be an array of positive whole numbers (settled questions at which to propose card changes)");
        foreach (var q in (s["questions"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var w = Str(q["id"]) ?? "?";
            foreach (var key in new[] { "showIf", "skipIf" })
            {
                if (!q.ContainsKey(key))
                    continue;
                List<JsonNode?> conditions = q[key] is JsonArray list ? list.ToList() : [q[key]];
                Need(conditions.Count > 0 && conditions.All(IsCondition),
                    $"{w}.{key} must be a condition {{\"q\",\"in\":[…]}}, {{\"q\",\"notIn\":[…]}} or {{\"q\",\"answered\":true}}, or a list of them");
            }

            Check(q, "removed", IsStr, $"{w}.removed must be a string saying why the question no longer applies");
            // #182 follow-up: `review` is something to review before Finish (a proposal on the page, or the agent's own item).
            Check(q, "kind", v => Str(v) is "single" or "multi" or "text" or "ranking" or "other" or "review", $"{w}.kind must be one of single|multi|text|ranking|other|review");
            Check(q, "review", v => v is JsonObject, $"{w}.review must be an object ({{\"proposal\",\"target\",\"status\"}})");
            Check(q, "preview", v => v is JsonObject p && p.All(e => IsStr(e.Value)), $"{w}.preview must be an object of strings ({{\"page\"}} or {{\"code\",\"lang\"}})");
        }
    }

    private static bool IsCondition(JsonNode? c) =>
        c is JsonObject o && Str(o["q"]) is { Length: > 0 }
        && (IsStrs(o["in"]) || IsStrs(o["notIn"]) || IsBool(o["answered"]));

    // ---- helpers ----

    private readonly record struct PatchTarget(bool Exists, JsonNode? Value);

    private static PatchTarget Get(JsonObject o, string key) => o.TryGetPropertyValue(key, out var v) ? new PatchTarget(true, v) : new PatchTarget(false, null);

    private static void Set(JsonObject o, string key, JsonNode? value)
    {
        if (value?.Parent is not null)
            value = value.DeepClone();
        o[key] = value;
    }

    private static GrillPatchException Bad(string message) => new(message);

    private static void Need(bool ok, string message)
    {
        if (!ok)
            throw Bad(message);
    }

    private static void Check(JsonObject o, string key, Func<JsonNode?, bool> ok, string message)
    {
        if (o.ContainsKey(key))
            Need(ok(o[key]), message);
    }

    private static void Texts(JsonObject o, IEnumerable<string> keys, string where)
    {
        foreach (var k in keys)
            Check(o, k, IsStr, $"{where}.{k} must be a string");
    }

    public static string? Str(JsonNode? v) => v is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static bool IsStr(JsonNode? v) => Str(v) is not null;

    private static bool IsStrs(JsonNode? v) => v is JsonArray a && a.All(IsStr);

    private static bool IsBool(JsonNode? v) => v is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False;

    private static bool IsCount(JsonNode? v) =>
        v is JsonValue n && n.GetValueKind() == JsonValueKind.Number && n.GetValue<double>() is var d && d >= 0 && Math.Floor(d) == d && double.IsFinite(d);

    // JSON.stringify of a string (the quoted form upstream puts in messages).
    private static string JsString(string s) => JsonValue.Create(s).ToJsonString(Compact);

    // What String(x) prints for a JSON value in a joined list: a string as is, a number or boolean as its JSON text, else empty.
    private static string JsText(JsonNode? v) => v switch
    {
        JsonValue value when value.GetValueKind() == JsonValueKind.String => value.GetValue<string>(),
        JsonValue value => value.ToJsonString(),
        _ => "",
    };

    private static string OneLine(string s) => string.Join(' ', s.Split((char[])null!, StringSplitOptions.RemoveEmptyEntries));
}
