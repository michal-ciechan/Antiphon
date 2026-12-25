// GitHub #255: herdr publishes its socket API as one JSON schema (docs/next/api/herdr-api.schema.json: the protocol, then
// request, success_response, error_response, event and subscription_event, each with $defs). This reads it into facts
// that compare: the methods (the request oneOf's method consts), the event kinds, every type's fields with a type
// signature and whether they are required, and every enum's values. Diff says what changed between two versions, which
// changes can break a client (a method, event, field or enum value removed; a field's type changed; a request field newly
// required; a response field no longer required; the protocol changed) and which of them Antiphon's own herdr client
// uses (HerdrUsedSurface). Behaviour the schema does not show (herdr 0.9's shorter Windows process list) is what the
// real contract rows catch. ASCII only.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Antiphon.Nightly
{
    /// <summary>GitHub #255: herdr's published API schema, read into comparable facts.</summary>
    public sealed class HerdrApiSchema
    {
        /// <summary>Where herdr publishes the schema in its repository.</summary>
        public const string SchemaPath = "docs/next/api/herdr-api.schema.json";

        /// <summary>The protocol constant's file, read when a schema carries no <c>protocol</c>.</summary>
        public const string WirePath = "src/protocol/wire.rs";

        /// <summary>The response sections: a client reads these.</summary>
        private static readonly HashSet<string> Responses = new HashSet<string>(StringComparer.Ordinal)
            { "success_response", "error_response", "event", "subscription_event" };

        private HerdrApiSchema(int? protocol, HashSet<string> methods, HashSet<string> events, Dictionary<string, string> fields,
            HashSet<string> values)
        {
            Protocol = protocol;
            Methods = methods;
            Events = events;
            Fields = fields;
            Values = values;
        }

        /// <summary>The schema's <c>protocol</c>; null when it has none.</summary>
        public int? Protocol { get; }

        /// <summary>The request methods (<c>pane.process_info</c>).</summary>
        public IReadOnlyCollection<string> Methods { get; }

        /// <summary>The event kinds of <c>event</c> and <c>subscription_event</c> (<c>pane_closed</c>).</summary>
        public IReadOnlyCollection<string> Events { get; }

        /// <summary><c>section/Type.field</c> to its signature (<c>string|null</c>, <c>array&lt;PaneProcessInfoProcess&gt;</c>), with <c> required</c> when it is.</summary>
        public IReadOnlyDictionary<string, string> Fields { get; }

        /// <summary><c>section/Enum=value</c> for every enum in a type's definitions.</summary>
        public IReadOnlyCollection<string> Values { get; }

        /// <summary>Reads a schema. A malformed one throws <see cref="HerdrUpstreamException"/>.</summary>
        public static HerdrApiSchema Parse(string json)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(json);
            }
            catch (JsonException e)
            {
                throw new HerdrUpstreamException("herdr's API schema is not valid JSON: " + e.Message, e);
            }

            using (doc)
            {
                var root = doc.RootElement;
                int? protocol = root.TryGetProperty("protocol", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out var n) ? n : null;
                var methods = new HashSet<string>(StringComparer.Ordinal);
                var events = new HashSet<string>(StringComparer.Ordinal);
                var fields = new Dictionary<string, string>(StringComparer.Ordinal);
                var values = new HashSet<string>(StringComparer.Ordinal);
                if (!root.TryGetProperty("schemas", out var sections) || sections.ValueKind != JsonValueKind.Object)
                    throw new HerdrUpstreamException("herdr's API schema has no schemas section.");

                foreach (var section in sections.EnumerateObject())
                {
                    if (section.Value.TryGetProperty("oneOf", out var variants) && variants.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var variant in variants.EnumerateArray())
                        {
                            if (variant.TryGetProperty("properties", out var vp) && vp.TryGetProperty("method", out var m)
                                && m.TryGetProperty("const", out var c) && c.ValueKind == JsonValueKind.String)
                                methods.Add(c.GetString());
                        }
                    }

                    if (!section.Value.TryGetProperty("$defs", out var defs) || defs.ValueKind != JsonValueKind.Object)
                        continue;
                    foreach (var def in defs.EnumerateObject())
                    {
                        if (def.Value.TryGetProperty("enum", out var e) && e.ValueKind == JsonValueKind.Array)
                        {
                            // Event kinds are compared as events, other enums as values: each change is counted once.
                            var eventKinds = def.Name.EndsWith("EventKind", StringComparison.Ordinal);
                            foreach (var v in e.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String))
                            {
                                if (eventKinds)
                                    events.Add(v.GetString());
                                else
                                    values.Add(section.Name + "/" + def.Name + "=" + v.GetString());
                            }
                        }

                        if (!def.Value.TryGetProperty("properties", out var props) || props.ValueKind != JsonValueKind.Object)
                            continue;
                        var required = new HashSet<string>(StringComparer.Ordinal);
                        if (def.Value.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var r in req.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.String))
                                required.Add(r.GetString());
                        }

                        foreach (var prop in props.EnumerateObject())
                            fields[section.Name + "/" + def.Name + "." + prop.Name] = Signature(prop.Value) + (required.Contains(prop.Name) ? " required" : "");
                    }
                }

                return new HerdrApiSchema(protocol, methods, events, fields, values);
            }
        }

        /// <summary>The protocol constant in herdr's <c>src/protocol/wire.rs</c>; null when it is not there.</summary>
        public static int? ProtocolFromWire(string source)
        {
            var match = Regex.Match(source ?? "", @"pub\s+const\s+PROTOCOL_VERSION\s*:\s*u32\s*=\s*(\d+)\s*;");
            return match.Success ? int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) : null;
        }

        /// <summary>What changed from <paramref name="before"/> to <paramref name="after"/>, breaking changes first.</summary>
        public static IReadOnlyList<HerdrApiChange> Diff(HerdrApiSchema before, HerdrApiSchema after, HerdrUsedSurface used)
        {
            var changes = new List<HerdrApiChange>();
            if (before.Protocol != after.Protocol)
            {
                changes.Add(new HerdrApiChange("protocol", "protocol", (before.Protocol?.ToString() ?? "none") + " -> " + (after.Protocol?.ToString() ?? "none"),
                    Breaking: true, Used: true));
            }

            foreach (var m in before.Methods.Except(after.Methods).OrderBy(x => x, StringComparer.Ordinal))
                changes.Add(new HerdrApiChange("method-removed", m, "method removed", true, used.Methods.Contains(m)));
            foreach (var m in after.Methods.Except(before.Methods).OrderBy(x => x, StringComparer.Ordinal))
                changes.Add(new HerdrApiChange("method-added", m, "method added", false, false));
            foreach (var e in before.Events.Except(after.Events).OrderBy(x => x, StringComparer.Ordinal))
                changes.Add(new HerdrApiChange("event-removed", e, "event kind removed", true, used.Events.Contains(e)));
            foreach (var e in after.Events.Except(before.Events).OrderBy(x => x, StringComparer.Ordinal))
                changes.Add(new HerdrApiChange("event-added", e, "event kind added", false, false));

            foreach (var key in before.Fields.Keys.Union(after.Fields.Keys).OrderBy(x => x, StringComparer.Ordinal))
            {
                var section = key.Substring(0, key.IndexOf('/'));
                var name = key.Substring(key.LastIndexOf('.') + 1);
                var response = Responses.Contains(section);
                var isUsed = used.Fields.Contains(name);
                var had = before.Fields.TryGetValue(key, out var old);
                var has = after.Fields.TryGetValue(key, out var now);
                if (had && !has)
                {
                    changes.Add(new HerdrApiChange("field-removed", key, "field removed (was " + old + ")", true, isUsed));
                }
                else if (!had && has)
                {
                    var required = now.EndsWith(" required", StringComparison.Ordinal);
                    changes.Add(new HerdrApiChange("field-added", key, "field added (" + now + ")", !response && required, isUsed && !response && required));
                }
                else if (old != now)
                {
                    var oldType = old.Replace(" required", "");
                    var newType = now.Replace(" required", "");
                    var wasRequired = old.EndsWith(" required", StringComparison.Ordinal);
                    var isRequired = now.EndsWith(" required", StringComparison.Ordinal);
                    var breaking = oldType != newType || (response ? wasRequired && !isRequired : !wasRequired && isRequired);
                    changes.Add(new HerdrApiChange("field-changed", key, old + " -> " + now, breaking, isUsed && breaking));
                }
            }

            foreach (var v in before.Values.Except(after.Values).OrderBy(x => x, StringComparer.Ordinal))
                changes.Add(new HerdrApiChange("value-removed", v, "enum value removed", true, used.Events.Contains(v.Substring(v.IndexOf('=') + 1))));
            foreach (var v in after.Values.Except(before.Values).OrderBy(x => x, StringComparer.Ordinal))
                changes.Add(new HerdrApiChange("value-added", v, "enum value added", false, false));

            return changes.OrderByDescending(c => c.Used).ThenByDescending(c => c.Breaking).ToList();
        }

        private static string Signature(JsonElement node)
        {
            if (node.ValueKind != JsonValueKind.Object)
                return "any";
            if (node.TryGetProperty("$ref", out var r) && r.ValueKind == JsonValueKind.String)
                return r.GetString().Substring(r.GetString().LastIndexOf('/') + 1);
            if (node.TryGetProperty("const", out var c))
                return "const:" + c.ToString();
            if (node.TryGetProperty("enum", out _))
                return "enum";
            foreach (var combinator in new[] { "anyOf", "oneOf", "allOf" })
            {
                if (node.TryGetProperty(combinator, out var list) && list.ValueKind == JsonValueKind.Array)
                {
                    var parts = list.EnumerateArray().Select(Signature).OrderBy(x => x, StringComparer.Ordinal).ToList();
                    return parts.Count == 1 ? parts[0] : combinator + "(" + string.Join(",", parts) + ")";
                }
            }

            var type = "any";
            if (node.TryGetProperty("type", out var t))
            {
                type = t.ValueKind == JsonValueKind.Array
                    ? string.Join("|", t.EnumerateArray().Select(x => x.GetString()).OrderBy(x => x, StringComparer.Ordinal))
                    : t.GetString();
            }

            if (node.TryGetProperty("items", out var items))
                type = type.Replace("array", "array<" + Signature(items) + ">");
            return type;
        }
    }

    /// <summary>
    /// GitHub #255: one API change. <see cref="Breaking"/>: a client can stop working; <see cref="Used"/>: Antiphon's herdr
    /// client uses the method, event or field.
    /// </summary>
    public sealed record HerdrApiChange(string Kind, string Item, string Detail, bool Breaking, bool Used);

    /// <summary>
    /// GitHub #255: what Antiphon's herdr client uses, read from its source (<c>src/Antiphon.SessionRunner.Herdr</c>): the
    /// method names it sends (<c>"pane.process_info"</c>), the event kinds it names (<c>"pane_closed"</c>), the JSON field names of
    /// its models (<c>[JsonPropertyName("foreground_processes")]</c>), and the verified protocol range (<c>HerdrProtocols.OldestVerified</c>
    /// to <c>NewestVerified</c>). Read each run, so it follows
    /// the client without a list to keep.
    /// </summary>
    public sealed class HerdrUsedSurface
    {
        public const string ClientDirectory = "src/Antiphon.SessionRunner.Herdr";

        private HerdrUsedSurface(HashSet<string> methods, HashSet<string> events, HashSet<string> fields, IReadOnlyList<int> verified)
        {
            Methods = methods;
            Events = events;
            Fields = fields;
            Verified = verified;
        }

        public IReadOnlySet<string> Methods { get; }

        public IReadOnlySet<string> Events { get; }

        public IReadOnlySet<string> Fields { get; }

        /// <summary>The protocols the herdr contract suite has passed against: every protocol from <c>HerdrProtocols.OldestVerified</c> to <c>NewestVerified</c>.</summary>
        public IReadOnlyList<int> Verified { get; }

        /// <summary>The verified range for messages, <c>20-22</c>.</summary>
        public string VerifiedRange => Verified.Count == 0 ? "none" : Verified.Min() + "-" + Verified.Max();

        /// <summary>Reads the client's source under <paramref name="repoRoot"/>; throws <see cref="HerdrUpstreamException"/> when it is not there.</summary>
        public static HerdrUsedSurface Scan(string repoRoot)
        {
            var dir = Path.Combine(repoRoot, ClientDirectory.Replace('/', Path.DirectorySeparatorChar));
            if (!Directory.Exists(dir))
                throw new HerdrUpstreamException("Antiphon's herdr client is not at " + dir + "; pass --repo-root <checkout>.");
            var methods = new HashSet<string>(StringComparer.Ordinal);
            var events = new HashSet<string>(StringComparer.Ordinal);
            var fields = new HashSet<string>(StringComparer.Ordinal);
            var verified = new List<int>();
            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
                         .Where(f => !f.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                                     && !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)))
            {
                var source = File.ReadAllText(file);
                foreach (Match m in Regex.Matches(source, "\"([a-z]+\\.[a-z_]+)\""))
                    methods.Add(m.Groups[1].Value);
                foreach (Match m in Regex.Matches(source, "\"([a-z]+(?:_[a-z]+)+)\""))
                    events.Add(m.Groups[1].Value);
                foreach (Match m in Regex.Matches(source, "JsonPropertyName\\(\"([^\"]+)\"\\)"))
                    fields.Add(m.Groups[1].Value);
                if (Path.GetFileName(file) == "HerdrProtocols.cs")
                    verified.AddRange(VerifiedProtocols(source));
            }

            return new HerdrUsedSurface(methods, events, fields, verified);
        }

        /// <summary>Builds one directly (tests).</summary>
        public static HerdrUsedSurface Of(IEnumerable<string> methods, IEnumerable<string> events, IEnumerable<string> fields, IEnumerable<int> verified) =>
            new HerdrUsedSurface(new HashSet<string>(methods, StringComparer.Ordinal), new HashSet<string>(events, StringComparer.Ordinal),
                new HashSet<string>(fields, StringComparer.Ordinal), verified.ToList());

        /// <summary>
        /// <c>public const int OldestVerified = V082;</c> and <c>public const int NewestVerified = V09;</c>, with <c>V082 = 20</c> and
        /// <c>V09 = 22</c>, read as 20, 21, 22. Empty when either end is missing.
        /// </summary>
        internal static IReadOnlyList<int> VerifiedProtocols(string source)
        {
            var constants = Regex.Matches(source, @"public\s+const\s+int\s+(\w+)\s*=\s*(\w+)\s*;").Cast<Match>()
                .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value, StringComparer.Ordinal);
            int? Resolve(string name, int depth) =>
                depth > 4 || !constants.TryGetValue(name, out var value) ? null
                : int.TryParse(value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n
                : Resolve(value, depth + 1);
            var oldest = Resolve("OldestVerified", 0);
            var newest = Resolve("NewestVerified", 0);
            if (oldest is not int low || newest is not int high || high < low)
                return Array.Empty<int>();
            return Enumerable.Range(low, high - low + 1).ToList();
        }
    }
}
