using Antiphon.SessionRunner.Contracts;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Shouldly;
using TUnit.Core;

namespace Antiphon.SessionRunner.Tests;

[Category("Unit"), Timeout(10_000)]
public sealed class HerdrSchemaTests
{
    private sealed record Rpc(Type? Parameters, string? Result = null, Type? Model = null, string? Getter = null);

    // A null result means the wrapper requires the response envelope but does not consume its payload.
    private static Dictionary<string, Rpc> Surface() => new()
    {
        ["ping"] = new(null, "pong"),
        ["events.subscribe"] = new(null, "subscription_started"),
        ["workspace.get"] = new(typeof(HerdrWorkspaceTargetParams), "workspace_info", typeof(HerdrWorkspaceInfo), "workspace"),
        ["workspace.list"] = new(null, "workspace_list", typeof(HerdrWorkspaceListEnvelope)),
        ["workspace.create"] = new(typeof(HerdrWorkspaceCreateParams), "workspace_created", typeof(HerdrWorkspaceCreateEnvelope)),
        ["workspace.report_metadata"] = new(typeof(HerdrWorkspaceReportMetadataParams)),
        ["tab.get"] = new(typeof(HerdrTabTargetParams), "tab_info", typeof(HerdrTabInfo), "tab"),
        ["tab.list"] = new(typeof(HerdrTabListParams), "tab_list", typeof(HerdrTabListEnvelope)),
        ["tab.create"] = new(typeof(HerdrTabCreateParams), "tab_created", typeof(HerdrTabCreateEnvelope)),
        ["tab.rename"] = new(typeof(HerdrTabRenameParams)),
        ["tab.close"] = new(typeof(HerdrTabTargetParams)),
        ["agent.start"] = new(typeof(HerdrAgentStartParams), "agent_started", typeof(HerdrAgentStartedEnvelope)),
        ["agent.list"] = new(null, "agent_list", typeof(HerdrAgentListEnvelope)),
        ["agent.rename"] = new(typeof(HerdrAgentRenameParams)),
        ["pane.split"] = new(typeof(HerdrPaneSplitParams), "pane_info", typeof(HerdrPaneEnvelope)),
        ["pane.get"] = new(typeof(HerdrPaneTargetParams), "pane_info", typeof(HerdrPaneEnvelope)),
        ["pane.list"] = new(typeof(HerdrPaneListParams), "pane_list", typeof(HerdrPaneListEnvelope)),
        ["pane.process_info"] = new(typeof(HerdrPaneProcessInfoParams), "pane_process_info", typeof(HerdrPaneProcessInfoEnvelope)),
        ["pane.read"] = new(typeof(HerdrPaneReadParams), "pane_read", typeof(HerdrPaneReadEnvelope)),
        ["pane.rename"] = new(typeof(HerdrPaneRenameParams)),
        ["pane.report_metadata"] = new(typeof(HerdrPaneReportMetadataParams)),
        ["pane.report_agent_session"] = new(typeof(HerdrPaneReportAgentSessionParams)),
        ["pane.send_text"] = new(typeof(HerdrPaneSendTextParams)),
        ["pane.send_keys"] = new(typeof(HerdrPaneSendKeysParams)),
        ["pane.close"] = new(typeof(HerdrPaneTargetParams)),
    };

    private static void CheckSends(Dictionary<string, Rpc> map)
    {
        var source = File.ReadAllText(Path.Combine(HerdrReleaseMatrix.Checkout, "src", "Antiphon.SessionRunner.Herdr", "HerdrClient.cs"));
        // Direct requests put the method after the ID, which can be a local or an inline expression.
        var calls = Regex.Matches(source,
            """(?:SendRequestAsync\(|SendCoreAsync\(|new HerdrRequest\([^,;]+,)\s*"([^"]+)"\s*,\s*(?:new )?(\w*)""");
        var sent = new HashSet<string>();
        foreach (Match call in calls)
        {
            var name = call.Groups[1].Value;
            sent.Add(name);
            if (!map.TryGetValue(name, out var rpc)) throw new InvalidDataException($"unmapped send {name}");
            var parameter = call.Groups[2].Value;
            if (parameter == "parameters")
            {
                name.ShouldBe("pane.report_metadata");
                source.ShouldContain("HerdrPaneReportMetadataParams parameters");
            }
            else parameter.ShouldBe(rpc.Parameters?.Name ?? "", name);
            HerdrServerProfile.CanLearn(name).ShouldBe(name != "ping", name);
        }
        calls.Count(m => m.Groups[1].Value == "pane.report_metadata").ShouldBe(2);
        sent.Order().ShouldBe(map.Keys.Order());
        sent.Count.ShouldBe(25);
        var getters = Regex.Matches(source, """RequireGetterPayload\(result, "(\w+)", "(\w+)", (.*)\);""");
        getters.Count.ShouldBe(2);
        foreach (Match getter in getters)
        {
            var rpc = map[getter.Groups[2].Value + ".get"];
            rpc.Result.ShouldBe(getter.Groups[1].Value);
            rpc.Getter.ShouldBe(getter.Groups[2].Value);
            var fields = rpc.Model!.GetProperties().Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()!.Name);
            foreach (Match name in Regex.Matches(getter.Groups[3].Value, "\"(\\w+)\""))
                fields.ShouldContain(name.Groups[1].Value);
        }
        var request = typeof(HerdrClient).GetNestedType("HerdrRequest", BindingFlags.NonPublic)!;
        request.GetProperties().Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()!.Name)
            .Order().ShouldBe(new[] { "id", "method", "params" });
    }

    [Test]
    public void Matches_every_release()
    {
        var releases = HerdrReleaseMatrix.Read();
        releases.Select(x => x.Version).ShouldBe(new[] { "0.8.2", "0.9.0", "0.9.1", "0.9.2", "0.9.3", "0.9.4", "0.9.5" });
        releases.Select(x => x.Protocol).ShouldBe(new[] { 20, 22, 22, 22, 22, 22, 22 });
        releases.Select(x => x.ArchiveSha256).Distinct().Count().ShouldBe(7);
        var map = Surface();
        CheckSends(map);
        var schemas = releases.GroupBy(x => x.SchemaSha256).ToList();
        schemas.Count.ShouldBe(4);
        foreach (var group in schemas)
        {
            var document = HerdrReleaseMatrix.Schema(group.First());
            document["schema_version"]!.GetValue<int>().ShouldBe(1);
            var schema = new Schema(document["schemas"]!);
            foreach (var release in group)
            {
                document["protocol"]!.GetValue<int>().ShouldBe(release.Protocol, release.Version);
                schema.Check(release, map);
            }
        }
        JsonSerializer.Deserialize<HerdrPaneInfo>("{}")!.PendingInput.ShouldBeNull();
        JsonSerializer.Deserialize<HerdrPaneInfo>("""{"pending_input":true}""")!.PendingInput.ShouldBe(true);
    }

    [Test]
    public void Detects_shape_damage()
    {
        var release = HerdrReleaseMatrix.Read().Single(x => x.Version == "0.9.5");
        var sections = HerdrReleaseMatrix.Schema(release)["schemas"]!;
        var map = Surface();
        new Schema(sections).Check(release, map);
        void Damage(string section, Action<JsonNode> change, string diagnostic)
        {
            var original = sections[section]!;
            var damaged = original.DeepClone();
            change(damaged);
            sections[section] = damaged;
            try
            {
                var error = Should.Throw<InvalidDataException>(() => new Schema(sections).Check(release, map));
                error.Message.ShouldBe("0.9.5 " + diagnostic);
                Console.WriteLine(error.Message);
            }
            finally { sections[section] = original; }
        }

        Damage("request", section =>
        {
            var methods = section["oneOf"]!.AsArray();
            methods.Remove(methods.Single(x => (string?)x!["properties"]!["method"]!["const"] == "pane.send_text"));
        }, "pane.send_text request.oneOf");
        Damage("success_response", section =>
        {
            var defs = section["$defs"]!;
            defs["PaneInfo"]!["properties"]!["shell_pid"] = new JsonObject();
            defs["PaneProcessInfo"]!["properties"]!.AsObject().Remove("shell_pid");
        }, "pane.process_info success_response.pane_process_info.process_info.shell_pid");
        Damage("subscription_event", section =>
            section["$defs"]!["PaneAgentStatusChangedEvent"]!["properties"]!.AsObject().Remove("agent_status"),
            "pane.agent_status_changed subscription_event.data.PaneAgentStatusChangedEvent.agent_status");
        var incomplete = Surface();
        incomplete.Remove("pane.process_info");
        Should.Throw<InvalidDataException>(() => CheckSends(incomplete)).Message.ShouldBe("unmapped send pane.process_info");
        var restored = new Schema(sections);
        restored.Check(release, map);
        sections["success_response"]!["$defs"]!["PaneInfo"]!["properties"]!["future"] = new JsonObject();
        restored.Check(release, map);
    }

    private sealed class Schema(JsonNode sections)
    {
        private readonly Dictionary<string, JsonNode> _requests = Variants(sections["request"]!, "method");
        private readonly Dictionary<string, JsonNode> _results = Variants(Resolve(sections["success_response"]!["properties"]!["result"]!), "type");
        private readonly Dictionary<string, JsonNode> _events = Variants(Resolve(sections["event"]!["properties"]!["data"]!), "type");
        private string _context = "";

        private static Dictionary<string, JsonNode> Variants(JsonNode shape, string key) =>
            shape["oneOf"]!.AsArray().ToDictionary(v => (string)v!["properties"]![key]!["const"]!, v => v!);

        // All references in the consumed surface are local to the given schema section.
        private static JsonNode Resolve(JsonNode shape)
        {
            var node = shape["anyOf"]?.AsArray().FirstOrDefault(x => x?["$ref"] is not null) ?? shape;
            if ((string?)node["$ref"] is not { } reference) return node;
            var parts = reference.Split('/');
            var section = node;
            while (section.Parent is { } parent && parent != node.Root["schemas"]) section = parent;
            if (parts.Length != 5 || parts[0] != "#" || parts[1] != "schemas" || parts[3] != "$defs"
                || node.Root["schemas"]![parts[2]] != section || section["$defs"]?[parts[4]] is not { } target)
                throw new InvalidDataException($"Missing local reference {reference}");
            return target;
        }

        private InvalidDataException Missing(string path) => new($"{_context} {path}");
        private JsonNode Field(JsonNode owner, string path, string name) =>
            owner["properties"]?[name] ?? throw Missing(path + "." + name);

        private void Model(JsonNode shape, Type type, string path)
        {
            var owner = Resolve(shape);
            foreach (var property in type.GetProperties())
            {
                if (property.GetCustomAttribute<JsonIgnoreAttribute>()?.Condition == JsonIgnoreCondition.Always) continue;
                var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? throw Missing(path + "." + property.Name);
                if (type == typeof(HerdrPaneInfo) && name == "pending_input")
                {
                    // CARD-0461 optional extension. A positive report still vetoes disposal.
                    owner["properties"]![name].ShouldBeNull();
                    continue;
                }
                var child = Field(owner, path, name);
                var target = property.PropertyType;
                if (target.IsGenericType && target.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
                {
                    child = child["items"] ?? throw Missing(path + "." + name + ".items");
                    target = target.GetGenericArguments()[0];
                }
                if (target.Assembly == typeof(HerdrClient).Assembly)
                    Model(child, target, path + "." + name);
            }
        }

        internal void Check(HerdrRelease release, Dictionary<string, Rpc> map)
        {
            _context = release.Version + " envelope";
            var request = sections["request"]!;
            Field(request, "request", "id");
            var success = sections["success_response"]!;
            Field(success, "success_response", "id");
            Field(success, "success_response", "result");
            var error = sections["error_response"]!;
            Field(error, "error_response", "id");
            var body = Resolve(Field(error, "error_response", "error"));
            Field(body, "error_response.error", "code");
            Field(body, "error_response.error", "message");
            foreach (var (method, rpc) in map)
            {
                _context = $"{release.Version} {method}";
                if (!_requests.TryGetValue(method, out var variant)) throw Missing("request.oneOf");
                var parameters = Resolve(Field(variant, "request", "params"));
                if (rpc.Parameters != null) Model(parameters, rpc.Parameters, "request.params");
                if (method == "events.subscribe") Subscriptions(parameters);
                if (rpc.Result is null) continue;
                if (!_results.TryGetValue(rpc.Result, out var result)) throw Missing("success_response." + rpc.Result);
                var path = "success_response." + rpc.Result;
                if (method == "ping") Ping(result, release.Version);
                if (rpc.Getter is { } getter)
                {
                    result = Resolve(Field(result, path, getter));
                    path += "." + getter;
                }
                if (rpc.Model != null) Model(result, rpc.Model, path);
            }
            foreach (var name in new[] { HerdrEventTypes.PaneClosedWire, HerdrEventTypes.PaneExitedWire,
                HerdrEventTypes.PaneAgentStatusChangedWire, HerdrEventTypes.PaneAgentStatusChangedWireDotted })
            {
                _context = $"{release.Version} {name}";
                var dotted = name == HerdrEventTypes.PaneAgentStatusChangedWireDotted;
                var section = dotted ? "subscription_event" : "event";
                var envelope = sections[section]!;
                if (!Resolve(Field(envelope, section, "event"))["enum"]!.AsArray().Any(v => (string?)v == name))
                    throw Missing(section + ".event");
                var data = Resolve(Field(envelope, section, "data"));
                if (dotted)
                {
                    var status = data["anyOf"]!.AsArray().SingleOrDefault(n =>
                        (string?)n!["$ref"] == "#/schemas/subscription_event/$defs/PaneAgentStatusChangedEvent")
                        ?? throw Missing("subscription_event.data.anyOf");
                    Model(status, typeof(HerdrPaneStatusEventData), "subscription_event.data.PaneAgentStatusChangedEvent");
                }
                else
                {
                    if (!_events.TryGetValue(name, out var shape)) throw Missing("event.data.oneOf");
                    Model(shape, name == HerdrEventTypes.PaneAgentStatusChangedWire
                        ? typeof(HerdrPaneStatusEventData) : typeof(HerdrPaneClosedEventData), "event.data." + name);
                }
            }
        }

        private void Subscriptions(JsonNode parameters)
        {
            var items = Field(parameters, "request.params", "subscriptions")["items"]!;
            var kinds = Variants(Resolve(items), "type");
            foreach (var kind in new[] { HerdrEventTypes.PaneClosedSubscribe, HerdrEventTypes.PaneExitedSubscribe,
                HerdrEventTypes.PaneAgentStatusChangedSubscribe })
            {
                if (!kinds.TryGetValue(kind, out var entry)) throw Missing("subscriptions." + kind);
                if (kind == HerdrEventTypes.PaneAgentStatusChangedSubscribe)
                    Model(entry, typeof(HerdrSubscription), "subscriptions." + kind);
            }
        }

        private void Ping(JsonNode result, string version)
        {
            Field(result, "pong", "version");
            Field(result, "pong", "protocol");
            var caps = Resolve(Field(result, "pong", "capabilities"));
            Field(caps, "pong.capabilities", "live_handoff");
            Field(caps, "pong.capabilities", "detached_server_daemon");
            if (version != "0.8.2")
                foreach (var key in new[] { "endpoint_protocol_generation", "surface_interest", "health_check" })
                    Field(caps, "pong.capabilities", key);
            if (version is not ("0.8.2" or "0.9.0" or "0.9.1"))
                Field(caps, "pong.capabilities", "ssh_agent_registration");

            var flags = new JsonObject();
            foreach (var (key, _) in caps["properties"]!.AsObject())
                flags[key] = key == "endpoint_protocol_generation" ? JsonValue.Create(3) : JsonValue.Create(true);
            var pong = JsonSerializer.SerializeToElement(new { capabilities = flags });
            var modern = version != "0.8.2";
            HerdrServerCapabilities.From(pong).ShouldBe(new HerdrServerCapabilities(true, true,
                modern ? 3 : null, modern, modern, modern && version is not ("0.9.0" or "0.9.1")));
        }
    }

    [Test]
    public void Requires_verified_targets()
    {
        var root = Directory.CreateTempSubdirectory("herdr-admission-");
        try
        {
            var candidate = Path.Combine(root.FullName, "candidate.exe");
            File.WriteAllText(candidate, "inert");
            var release = HerdrReleaseMatrix.Read().Single(r => r.Version == "0.9.5");
            var zip = Path.Combine(root.CreateSubdirectory(release.Version).FullName, HerdrReleaseMatrix.ArchiveName);
            var extractions = 0;
            string Resolve(string? pin, HerdrRelease selected, string? explicitPath) =>
                HerdrReleaseMatrix.Resolve(pin, explicitPath, candidate, root.FullName, [selected],
                    () => root.CreateSubdirectory("out-" + ++extractions));
            string Archive(params string[] entries)
            {
                using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
                    foreach (var name in entries)
                    {
                        using var output = new StreamWriter(archive.CreateEntry(name).Open());
                        output.Write("inert");
                    }
                return HerdrReleaseMatrix.Digest(File.ReadAllBytes(zip));
            }

            var hash = Archive("package/herdr.exe");
            Should.Throw<InvalidDataException>(() => Resolve(release.Version, release, candidate))
                .Message.ShouldContain("SHA-256");
            extractions.ShouldBe(0);
            var valid = release with { ArchiveSha256 = hash };
            var executable = Resolve(release.Version, valid, candidate);
            executable.ShouldBe(Path.Combine(root.FullName, "out-1", "package", "herdr.exe"));
            File.ReadAllText(executable).ShouldBe("inert");
            Resolve(null, release, null).ShouldBe(candidate);
            Resolve(null, release, executable).ShouldBe(executable);
            Should.Throw<FileNotFoundException>(() => Resolve(null, release, zip + ".missing"));
            Should.Throw<InvalidDataException>(() => Resolve("0.9.9", valid, candidate));
            File.Delete(zip);
            Should.Throw<FileNotFoundException>(() => Resolve(release.Version, valid, candidate));
            extractions.ShouldBe(1);

            foreach (var entries in new[] { new[] { "readme" }, new[] { "herdr.exe", "other.exe" }, new[] { "../herdr.exe" } })
            {
                var shape = release with { ArchiveSha256 = Archive(entries) };
                Should.Throw<InvalidDataException>(() => Resolve(release.Version, shape, candidate));
                File.Delete(zip);
            }
            File.Exists(Path.Combine(root.FullName, "herdr.exe")).ShouldBeFalse();

            var pong = new HerdrServerInfo("0.9.5", 22, "42:17");
            HerdrReleaseMatrix.RequireReady(pong, "42:17", release);
            foreach (var different in new[] { pong with { Version = "0.9.4" }, pong with { Protocol = 20 },
                pong with { InstanceId = "42:18" } })
                Should.Throw<InvalidDataException>(() => HerdrReleaseMatrix.RequireReady(different, "42:17", release));

            HerdrClient Endpoint(string name) => new(new HerdrSettings { Enabled = true, SocketPath = Path.Combine(root.FullName, name) });
            var owned = Endpoint("owned");
            var ambient = Endpoint("default");
            HerdrCodexTurn.SelectClient("0.9.5", owned, ambient).ResolveSocketPath().ShouldBe(Path.Combine(root.FullName, "owned"));
            HerdrCodexTurn.SelectClient(null, null, ambient).ShouldBeSameAs(ambient);
            Should.Throw<InvalidOperationException>(() => HerdrCodexTurn.SelectClient("0.9.5", null, ambient));
            CheckTurnEvidence();
        }
        finally { root.Delete(true); }
    }
    private static void CheckTurnEvidence()
    {
        var session = Guid.NewGuid();
        const string prompt = "Send the complete test prompt including nonce-12345";
        const string reply = "scripted reply";
        static TimeSpan Ms(int n) => TimeSpan.FromMilliseconds(n);
        HerdrCodexTurn.Entry Entry(long sequence, string kind, string? text, string? reason = null) =>
            new(new RunnerTranscriptEvent(session, sequence, kind, null, null, null, null, text,
                null, null, null, null, reason), Ms((int)sequence));
        var user = Entry(11, TranscriptKinds.UserPrompt, prompt);
        var answer = Entry(12, TranscriptKinds.AssistantText, reply);
        var end = Entry(13, TranscriptKinds.TurnEnd, null);
        HerdrCodexTurn.Status[] live = [new("p", "working", Ms(0)), new("p", "done", Ms(9))];
        HerdrCodexTurn.Verdict Check(HerdrCodexTurn.Entry[]? transcript = null,
            HerdrCodexTurn.Status[]? statuses = null, bool post = true) =>
            HerdrCodexTurn.Evaluate(session, "p", 10, prompt, reply, post, transcript ?? [user, answer, end],
                statuses ?? live, Ms(20));
        var valid = Check();
        valid.Receipt.ShouldBeTrue();
        valid.Done.ShouldBe(Ms(9));
        Check(post: false).Receipt.ShouldBeFalse();
        Check([Entry(11, TranscriptKinds.UserPrompt, "nonce-12345"), answer, end]).Receipt.ShouldBeFalse();
        Check([Entry(10, TranscriptKinds.UserPrompt, prompt), answer, end]).Receipt.ShouldBeFalse();
        Check([user, Entry(12, TranscriptKinds.AssistantText, "other"), end]).Receipt.ShouldBeFalse();
        Check([user, answer, Entry(13, TranscriptKinds.TurnEnd, null, TranscriptKinds.StopReasons.Cancelled)]).Receipt.ShouldBeFalse();
        Check([user, Entry(12, TranscriptKinds.UserPrompt, "interrupt"), answer, end]).Receipt.ShouldBeFalse();
        Check([user, answer]).Receipt.ShouldBeFalse();
        Check(statuses: [new("p", "done", Ms(0)), live[1]]).Done.ShouldBeNull();
        Check(statuses: [live[0], new("other", "done", Ms(9))]).Done.ShouldBeNull();
        Check(statuses: [live[0], new("p", "done", Ms(21))]).Done.ShouldBeNull();
        Check(statuses: [live[0], new("p", "done", Ms(19))]).Done.ShouldBe(Ms(19));
    }
}
